using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>Who opened the pipe, for the log.</summary>
    public sealed record ConnectorCaller(int ProcessId, string ProcessName);

    /// <summary>
    /// The connector's named pipe. Only the Windows account AppRefiner runs as can open it, and
    /// never over the network. One request per connection; requests are handled one at a time
    /// (the handler touches the session, App Designer and the UI), so a request that arrives while
    /// another is being handled waits its turn, in order, for up to the queue wait
    /// (<see cref="DefaultQueueTimeout"/>), and only then is answered "busy". Agents call tools in
    /// parallel: those calls queue instead of failing. A handler that only waits from some point on gives its turn up
    /// (<see cref="ConnectorTurn.Release"/>). A caller that disconnects while it waits isn't run.
    /// <para>
    /// The server exists only while it runs: <see cref="Stop"/> (or never starting it) means no
    /// pipe by that name exists at all.
    /// </para>
    /// </summary>
    public sealed class ConnectorPipeServer : IDisposable
    {
        /// <summary>
        /// Pipe instances: connected callers (one running, the rest waiting their turn) plus one listening. A caller past
        /// this waits for a free instance until the MCP server's connect timeout (3 s) and is told AppRefiner didn't answer.
        /// </summary>
        public const int MaxConnections = 64;

        private const int MaxInstances = MaxConnections;

        /// <summary>How long a request waits for the one before it before it's answered "busy".</summary>
        public static readonly TimeSpan DefaultQueueTimeout = TimeSpan.FromSeconds(60);

        public static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(10);

        private readonly string pipeName;
        private readonly Func<ConnectorRequest, ConnectorCaller?, CancellationToken, Task<ConnectorResponse>> handler;
        private readonly Func<string> busyMessage;
        private readonly TimeSpan queueTimeout;
        private readonly SemaphoreSlim working = new(1, 1);
        private readonly SemaphoreSlim slots = new(MaxInstances, MaxInstances);
        private readonly object sync = new();
        private CancellationTokenSource? stopping;
        private Task? loop;
        private int liveInstances;

        /// <summary>Why the server stopped on its own (the name was taken, say), or null.</summary>
        public string? Fault { get; private set; }

        public bool IsRunning => loop is { IsCompleted: false };

        /// <param name="pipeName">Normally <see cref="ConnectorProtocol.PipeNameForCurrentUser"/>; tests use their own.</param>
        /// <param name="handler">Answers one request. Runs on a pool thread, one at a time.</param>
        /// <param name="busyMessage">What a caller that waited past the queue wait is told is going on.</param>
        /// <param name="queueTimeout">How long a request waits for the one before it; <see cref="DefaultQueueTimeout"/> if null.</param>
        public ConnectorPipeServer(string pipeName,
            Func<ConnectorRequest, ConnectorCaller?, CancellationToken, Task<ConnectorResponse>> handler,
            Func<string>? busyMessage = null, TimeSpan? queueTimeout = null)
        {
            this.pipeName = pipeName;
            this.handler = handler;
            this.busyMessage = busyMessage ?? (() => "AppRefiner is handling another connector request.");
            this.queueTimeout = queueTimeout ?? DefaultQueueTimeout;
        }

        /// <summary>
        /// Creates the first pipe instance before returning, so a name already taken (by another
        /// process, or another AppRefiner) fails here rather than later. Throws on failure.
        /// </summary>
        public void Start()
        {
            lock (sync)
            {
                if (IsRunning) return;
                Fault = null;
                if (!slots.Wait(0)) throw new InvalidOperationException("The previous connector server hasn't finished stopping.");
                NamedPipeServerStream first;
                try
                {
                    first = CreateInstance(); // throws if the name is in use
                }
                catch
                {
                    slots.Release();
                    throw;
                }
                stopping = new CancellationTokenSource();
                loop = Task.Run(() => ListenAsync(first, stopping.Token));
            }
        }

        public void Stop()
        {
            Task? running;
            lock (sync)
            {
                stopping?.Cancel();
                running = loop;
                loop = null;
            }
            try
            {
                running?.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
            }
        }

        public void Dispose() => Stop();

        private NamedPipeServerStream CreateInstance()
        {
            var options = PipeOptions.Asynchronous | PipeOptions.WriteThrough;
            // The first instance must be ours: if any other process already holds the name,
            // creating it fails instead of joining someone else's pipe.
            if (Interlocked.Increment(ref liveInstances) == 1) options |= PipeOptions.FirstPipeInstance;
            try
            {
                return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, MaxInstances,
                    PipeTransmissionMode.Byte, options, 0, 0, CreateSecurity());
            }
            catch
            {
                Interlocked.Decrement(ref liveInstances);
                throw;
            }
        }

        /// <summary>The current user only; network logons denied outright.</summary>
        public static PipeSecurity CreateSecurity()
        {
            var user = WindowsIdentity.GetCurrent().User
                       ?? throw new InvalidOperationException("The current Windows account has no SID.");
            var security = new PipeSecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            return security;
        }

        private async Task ListenAsync(NamedPipeServerStream first, CancellationToken cancellation)
        {
            NamedPipeServerStream? next = first;
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    next ??= await NextInstanceAsync(cancellation).ConfigureAwait(false);
                    var pipe = next;
                    next = null;
                    try
                    {
                        await pipe.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
                    }
                    catch
                    {
                        Release(pipe);
                        throw;
                    }
                    _ = Task.Run(() => ServeAsync(pipe, cancellation));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Fault = ex.Message;
                Debug.Log($"Connector: the pipe server stopped: {ex}");
            }
            finally
            {
                if (next != null) Release(next);
            }
        }

        private async Task<NamedPipeServerStream> NextInstanceAsync(CancellationToken cancellation)
        {
            await slots.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                return CreateInstance();
            }
            catch
            {
                slots.Release();
                throw;
            }
        }

        private void Release(NamedPipeServerStream pipe)
        {
            try
            {
                pipe.Dispose();
            }
            catch (Exception)
            {
            }
            Interlocked.Decrement(ref liveInstances);
            slots.Release();
        }

        private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancellation)
        {
            try
            {
                ConnectorRequest? request = await ReadRequestAsync(pipe, cancellation).ConfigureAwait(false);
                if (request == null) return;

                ConnectorResponse response;
                // The caller sends nothing more: a read that ends means it went away (the agent stopped the call). Then the
                // request stops waiting for its turn (it's never run) or its handler is cancelled.
                using var callerGone = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                using var stopWatching = new CancellationTokenSource();
                var watch = WatchDisconnectAsync(pipe, callerGone, stopWatching.Token);
                try
                {
                    // Its turn: requests are handled one at a time, in the order they arrive.
                    bool turn;
                    try
                    {
                        turn = await working.WaitAsync(queueTimeout, callerGone.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                    {
                        Debug.Log($"Connector: '{request.Tool}' was dropped: the caller went away while it waited for its turn.");
                        return;
                    }
                    if (!turn)
                    {
                        response = ConnectorResponse.Failure(request.Id, ConnectorProtocol.ErrorBusy,
                            $"{busyMessage().TrimEnd('.')} (waited {queueTimeout.TotalSeconds:F0} s for it to finish; try again).");
                    }
                    else
                    {
                        response = await RunAsync(request, pipe, callerGone.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    stopWatching.Cancel();
                    await watch.ConfigureAwait(false);
                }
                await TryWriteAsync(pipe, response, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Debug.Log($"Connector: a connection failed: {ex.Message}");
            }
            finally
            {
                Release(pipe);
            }
        }

        /// <summary>Runs the handler holding the turn (which it may give up: <see cref="ConnectorTurn"/>); always gives it back.</summary>
        private async Task<ConnectorResponse> RunAsync(ConnectorRequest request, NamedPipeServerStream pipe, CancellationToken token)
        {
            var turn = new ConnectorTurn.Turn(working);
            ConnectorTurn.Enter(turn);
            try
            {
                var response = await handler(request, Caller(pipe), token).ConfigureAwait(false);
                response.Id = request.Id;
                return response;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.Log($"Connector: request '{request.Tool}' failed: {ex}");
                return ConnectorResponse.Failure(request.Id, ConnectorProtocol.ErrorFailed, ex.Message);
            }
            finally
            {
                turn.Release();
                ConnectorTurn.Enter(null);
            }
        }

        /// <summary>Cancels <paramref name="callerGone"/> when the caller's end of the pipe closes; ends when <paramref name="stop"/> is cancelled.</summary>
        private static async Task WatchDisconnectAsync(NamedPipeServerStream pipe, CancellationTokenSource callerGone, CancellationToken stop)
        {
            try
            {
                var one = new byte[1];
                await pipe.ReadAsync(one, stop).ConfigureAwait(false); // 0 bytes (or an error): the caller is gone
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
            }
            if (stop.IsCancellationRequested) return;
            try
            {
                callerGone.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>One request line within <see cref="RequestReadTimeout"/>; null when there is none (answered if it was bad).</summary>
        private static async Task<ConnectorRequest?> ReadRequestAsync(NamedPipeServerStream pipe, CancellationToken cancellation)
        {
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            readTimeout.CancelAfter(RequestReadTimeout);
            try
            {
                return await ConnectorProtocol.ReadLineAsync<ConnectorRequest>(
                    pipe, ConnectorProtocol.MaxRequestBytes, readTimeout.Token).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                await TryWriteAsync(pipe, ConnectorResponse.Failure(0, ConnectorProtocol.ErrorInvalid, ex.Message), cancellation).ConfigureAwait(false);
                return null;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                return null; // no request line within the limit: drop the connection
            }
        }

        private static async Task TryWriteAsync(NamedPipeServerStream pipe, ConnectorResponse response, CancellationToken cancellation)
        {
            try
            {
                if (!pipe.IsConnected) return;
                await ConnectorProtocol.WriteLineAsync(pipe, response, cancellation).ConfigureAwait(false);
                pipe.WaitForPipeDrain();
            }
            catch (IOException)
            {
                // The caller went away (the agent stopped the call): nothing to tell.
            }
        }

        private static ConnectorCaller? Caller(NamedPipeServerStream pipe)
        {
            try
            {
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out uint pid)) return null;
                string name;
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                    name = process.ProcessName;
                }
                catch (ArgumentException)
                {
                    name = "(exited)";
                }
                return new ConnectorCaller((int)pid, name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);
    }
}
