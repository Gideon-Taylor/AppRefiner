namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>
    /// The current connector request's turn (<see cref="ConnectorPipeServer"/> handles requests one at a time). A handler
    /// that only waits from some point on (submit_changes and request_definition_work waiting for the developer's answer)
    /// gives its turn up with <see cref="Release"/>, so the agent's other calls run meanwhile instead of queueing behind
    /// the wait. What it does after must not need the turn (ticket state is locked on its own).
    /// </summary>
    public static class ConnectorTurn
    {
        private static readonly AsyncLocal<Turn?> current = new();

        internal sealed class Turn
        {
            private readonly SemaphoreSlim working;
            private int held = 1;

            public Turn(SemaphoreSlim working)
            {
                this.working = working;
            }

            /// <summary>Gives the turn back, once; later calls do nothing.</summary>
            public void Release()
            {
                if (Interlocked.Exchange(ref held, 0) == 1) working.Release();
            }
        }

        /// <summary>The server: the request now running holds <paramref name="turn"/> (flows into its handler).</summary>
        internal static void Enter(Turn? turn) => current.Value = turn;

        /// <summary>Gives the current request's turn to the next request. Outside a connector request, or once given up, does nothing.</summary>
        public static void Release() => current.Value?.Release();
    }
}
