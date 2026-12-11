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
    /// parallel: those calls queue instead of failing.
    /// <para>
    /// The server exists only while it runs: <see cref="Stop"/> (or never starting it) means no
    /// pipe by that name exists at all.
    /// </para>
    /// </summary>
    public sealed class ConnectorPipeServer : IDisposable
    {
        /// <summary>One instance handles a request; the others are connected callers waiting their turn (and one listening).</summary>
        private const int MaxInstances = 16;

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
                // Its turn: requests are handled one at a time, in the order they arrive.
                if (!await working.WaitAsync(queueTimeout, cancellation).ConfigureAwait(false))
                {
                    response = ConnectorResponse.Failure(request.Id, ConnectorProtocol.ErrorBusy,
                        $"{busyMessage()} (waited {queueTimeout.TotalSeconds:F0} s for it to finish; try again)".Replace(". (", " ("));
                }
                else if (!pipe.IsConnected)
                {
                    // The caller gave up while it waited (the agent stopped the call): don't run it.
                    working.Release();
                    Debug.Log($"Connector: '{request.Tool}' was dropped while it waited for its turn.");
                    return;
                }
                else
                {
                    try
                    {
                        response = await handler(request, Caller(pipe), cancellation).ConfigureAwait(false);
                        response.Id = request.Id;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Debug.Log($"Connector: request '{request.Tool}' failed: {ex}");
                        response = ConnectorResponse.Failure(request.Id, ConnectorProtocol.ErrorFailed, ex.Message);
                    }
                    finally
                    {
                        working.Release();
                    }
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
