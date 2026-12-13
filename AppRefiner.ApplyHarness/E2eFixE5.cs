using System.IO.Pipes;
using System.Text.Json.Nodes;
using AppRefiner.CodeAssist.Connector;

static partial class E2eFixTests
{
    static async Task<ConnectorResponse?> Call(string pipeName, string tool, int id)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(3000);
        await ConnectorProtocol.WriteLineAsync(pipe, new ConnectorRequest { Id = id, Tool = tool }, CancellationToken.None);
        return await ConnectorProtocol.ReadLineAsync<ConnectorResponse>(pipe, ConnectorProtocol.MaxResponseBytes, CancellationToken.None);
    }

    static void E5()
    {
        // Several tools called at once (the agent calls them in parallel): they queue and each is answered, one at a time.
        int running = 0, most = 0, handled = 0;
        var order = new List<string>();
        async Task<ConnectorResponse> Slow(ConnectorRequest request, ConnectorCaller? caller, CancellationToken token)
        {
            int now = Interlocked.Increment(ref running);
            lock (order) { most = Math.Max(most, now); order.Add(request.Tool); }
            await Task.Delay(300, token);
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref handled);
            return ConnectorResponse.Success(request.Id, new JsonObject { ["tool"] = request.Tool });
        }
        string name = "AppRefiner.E5Test." + Guid.NewGuid().ToString("N");
        using (var server = new ConnectorPipeServer(name, Slow))
        {
            server.Start();
            var calls = Enumerable.Range(1, 5).Select(i => Call(name, "tool" + i, i)).ToArray();
            Task.WaitAll(calls, TimeSpan.FromSeconds(20));
            var answers = calls.Select(c => c.IsCompletedSuccessfully ? c.Result : null).ToList();
            Check(answers.All(a => a is { Ok: true }), $"E5: 5 concurrent calls all answered ok ({string.Join(", ", answers.Select(a => a == null ? "none" : a.Ok ? "ok" : a.ErrorKind + ": " + a.Error))})");
            Check(answers.Select((a, i) => a?.Id == i + 1 && a.Result?["tool"]?.GetValue<string>() == "tool" + (i + 1)).All(x => x), "E5: each answer is its own request's");
            Check(most == 1 && handled == 5, $"E5: handled one at a time (most at once {most}, handled {handled})");
        }

        // A request still waiting when the queue wait runs out is answered busy (the old answer, only later).
        name = "AppRefiner.E5Test." + Guid.NewGuid().ToString("N");
        async Task<ConnectorResponse> Long(ConnectorRequest request, ConnectorCaller? caller, CancellationToken token)
        {
            await Task.Delay(1500, token);
            return ConnectorResponse.Success(request.Id, new JsonObject());
        }
        using (var server = new ConnectorPipeServer(name, Long, queueTimeout: TimeSpan.FromMilliseconds(300)))
        {
            server.Start();
            var first = Call(name, "sync_project", 1);
            Thread.Sleep(200);
            var started = DateTime.UtcNow;
            var second = Call(name, "list_tickets", 2);
            Task.WaitAll(new Task[] { first, second }, TimeSpan.FromSeconds(10));
            double waited = (DateTime.UtcNow - started).TotalMilliseconds;
            Check(first.Result is { Ok: true }, "E5: the long request is answered");
            Check(second.Result is { Ok: false, ErrorKind: ConnectorProtocol.ErrorBusy } r && r.Error!.Contains("waited"),
                $"E5: past the queue wait: busy ({second.Result?.ErrorKind}: {second.Result?.Error})");
            Check(waited >= 250, $"E5: busy only after waiting ({waited:F0} ms)");
        }
        Check(ConnectorPipeServer.DefaultQueueTimeout == TimeSpan.FromSeconds(60), "E5: the default queue wait is 60 s");

        // Review fix 7: a caller that disconnects while it waits for its turn is never run.
        name = "AppRefiner.E5Test." + Guid.NewGuid().ToString("N");
        var ran = new List<string>();
        async Task<ConnectorResponse> Track(ConnectorRequest request, ConnectorCaller? caller, CancellationToken token)
        {
            lock (ran) ran.Add(request.Tool);
            await Task.Delay(request.Tool == "long" ? 1000 : 10, token);
            return ConnectorResponse.Success(request.Id, new JsonObject());
        }
        using (var server = new ConnectorPipeServer(name, Track))
        {
            server.Start();
            var first = Call(name, "long", 1);
            Thread.Sleep(200);
            using (var quitter = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                quitter.Connect(3000);
                ConnectorProtocol.WriteLineAsync(quitter, new ConnectorRequest { Id = 2, Tool = "gave_up" }, CancellationToken.None).Wait();
                Thread.Sleep(200);
            } // disconnects while "long" runs
            var third = Call(name, "after", 3);
            Task.WaitAll(new Task[] { first, third }, TimeSpan.FromSeconds(10));
            Thread.Sleep(200);
            Check(first.Result is { Ok: true } && third.Result is { Ok: true }, "E5: the others are answered");
            lock (ran) Check(!ran.Contains("gave_up") && ran.SequenceEqual(new[] { "long", "after" }),
                $"E5: the caller that gave up while waiting isn't run (ran {string.Join(", ", ran)})");
        }

        // Review fix 8: a handler that gives up its turn while it waits (submit_changes waiting for the developer) lets the
        // next request run meanwhile, even past a short queue wait.
        name = "AppRefiner.E5Test." + Guid.NewGuid().ToString("N");
        int yRunning = 0, yMost = 0;
        async Task<ConnectorResponse> Yielding(ConnectorRequest request, ConnectorCaller? caller, CancellationToken token)
        {
            if (request.Tool == "submit_changes")
            {
                ConnectorTurn.Release();
                ConnectorTurn.Release(); // twice is harmless
                await Task.Delay(1500, token);
            }
            else
            {
                int now = Interlocked.Increment(ref yRunning);
                lock (order) yMost = Math.Max(yMost, now);
                await Task.Delay(100, token);
                Interlocked.Decrement(ref yRunning);
            }
            return ConnectorResponse.Success(request.Id, new JsonObject { ["tool"] = request.Tool });
        }
        using (var server = new ConnectorPipeServer(name, Yielding, queueTimeout: TimeSpan.FromMilliseconds(300)))
        {
            server.Start();
            var submit = Call(name, "submit_changes", 1);
            Thread.Sleep(200);
            var started = DateTime.UtcNow;
            var list = Call(name, "list_tickets", 2);
            list.Wait(TimeSpan.FromSeconds(10));
            double took = (DateTime.UtcNow - started).TotalMilliseconds;
            submit.Wait(TimeSpan.FromSeconds(10));
            Check(list.Result is { Ok: true } && took < 1000, $"E5: list_tickets runs while submit_changes waits ({list.Result?.ErrorKind} {list.Result?.Error}, {took:F0} ms)");
            Check(submit.Result is { Ok: true }, "E5: submit_changes still answered");
            yMost = 0;
            var again = Enumerable.Range(3, 3).Select(i => Call(name, "status", i)).ToArray();
            Task.WaitAll(again, TimeSpan.FromSeconds(10));
            Check(again.All(a => a.Result is { Ok: true }) && yMost == 1, $"E5: after a released turn, requests still run one at a time (most at once {yMost})");
        }
        Check(ConnectorPipeServer.MaxConnections >= 64, $"E5: room for many queued callers ({ConnectorPipeServer.MaxConnections})");
    }
}
