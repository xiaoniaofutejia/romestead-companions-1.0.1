using System.Text.Json;

namespace RomesteadBot;

static class PlayConsole
{
    public static void Run(string[] args)
    {
        var (port, role) = ParseSession(args, 3, "session <本地端口> <测试角色名>");
        WithCancellation(cancellation =>
        {
            using var game = GameSession.Open(port, role, cancellation);
            Console.WriteLine($"SESSION {game.PlayerId} {game.WorldId}");
            Write("STATE", game.Read(cancellation));
            while (true)
            {
                var read = Console.In.ReadLineAsync(cancellation).AsTask();
                while (!read.IsCompleted) game.Wait(100, cancellation);
                string? line = read.GetAwaiter().GetResult();
                if (line == null || line == "exit") break;
                try
                {
                    var action = JsonSerializer.Deserialize<PlayAction>(line, PlayJson.Options)
                        ?? throw new JsonException("动作为空。");
                    Write("RESULT", game.Execute(action, cancellation));
                }
                catch (JsonException)
                {
                    Write("RESULT", PlayOutcome.Reject("无法解析动作 JSON。"));
                }
                Write("STATE", game.Read(cancellation));
            }
        });
    }

    public static (int port, string role) ParseSession(string[] args, int length, string usage)
    {
        if (args.Length != length || !ushort.TryParse(args[1], out var port) || port == 0 || string.IsNullOrWhiteSpace(args[2]))
            throw new ArgumentException("用法: RomesteadBot " + usage);
        return (port, args[2]);
    }

    public static void WithCancellation(Action<CancellationToken> action)
    {
        using var cancellation = new CancellationTokenSource();
        void OnCancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            cancellation.Cancel();
        }

        Console.CancelKeyPress += OnCancel;
        try
        {
            action(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.WriteLine("会话已取消。");
            Environment.ExitCode = 2;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
        }
    }

    public static void Write<T>(string prefix, T payload)
        => Console.WriteLine(prefix + " " + JsonSerializer.Serialize(payload, PlayJson.Options));
}

