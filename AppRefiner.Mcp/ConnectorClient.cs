using AppRefiner.CodeAssist.Connector;
using System.IO.Pipes;
using System.Text.Json.Nodes;

namespace AppRefiner.Mcp
{
    /// <summary>AppRefiner couldn't be reached at all: not running, no session open, or busy past the wait.</summary>
    public sealed class ConnectorUnavailableException : Exception
    {
        public ConnectorUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// One request to AppRefiner's connector pipe per call. It checks that the pipe belongs to the
    /// same Windows account (<see cref="PipeOptions.CurrentUserOnly"/>), so a pipe of the same name
    /// created by anyone else is refused.
    /// </summary>
    public sealed class ConnectorClient
    {
        public const string ClientName = "AppRefiner.Mcp/1.0";

        public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(3);

        private readonly string pipeName;
        private readonly TimeSpan connectTimeout;
        private long nextId;

        /// <summary>The session folder, sent with every request.</summary>
        public string Folder { get; }

        public ConnectorClient(string pipeName, string folder, TimeSpan? connectTimeout = null)
        {
            this.pipeName = pipeName;
            Folder = folder;
            this.connectTimeout = connectTimeout ?? DefaultConnectTimeout;
        }

        public async Task<ConnectorResponse> CallAsync(string tool, JsonObject? args, TimeSpan responseTimeout, CancellationToken cancellation)
        {
            var request = new ConnectorRequest
            {
                Id = Interlocked.Increment(ref nextId),
                Tool = tool,
                Args = args,
                Folder = Folder,
                Client = ClientName,
            };

            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync((int)connectTimeout.TotalMilliseconds, cancellation).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                throw new ConnectorUnavailableException(
                    "AppRefiner didn't answer. Either AppRefiner isn't running, no code assist session is open in it " +
                    "(the developer starts one in App Designer with the palette command \"Code Assist: Start Session\"), " +
                    "or it is busy with a long request.", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new ConnectorUnavailableException("The connector pipe isn't owned by this Windows account; refusing to use it.", ex);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(responseTimeout);
            try
            {
                await ConnectorProtocol.WriteLineAsync(pipe, request, timeout.Token).ConfigureAwait(false);
                var response = await ConnectorProtocol.ReadLineAsync<ConnectorResponse>(pipe, ConnectorProtocol.MaxResponseBytes, timeout.Token)
                    .ConfigureAwait(false);
                if (response == null)
                    throw new ConnectorUnavailableException("AppRefiner closed the connection without answering (it may have closed, or the session ended).");
                if (response.Id != request.Id && response.Id != 0)
                    throw new InvalidDataException($"The answer is for request {response.Id}, not {request.Id}.");
                return response;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new ConnectorUnavailableException($"AppRefiner didn't answer {tool} within {responseTimeout.TotalMinutes:F0} minutes.");
            }
            catch (IOException ex)
            {
                throw new ConnectorUnavailableException($"The connection to AppRefiner broke: {ex.Message}", ex);
            }
        }
    }
}
