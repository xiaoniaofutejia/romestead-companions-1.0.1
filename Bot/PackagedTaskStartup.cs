#if ROMESTEAD_PUBLIC_MOD
using System.Text;

public static class StartupHook
{
    public static void Initialize()
    {
        string run = Environment.GetEnvironmentVariable("ROMESTEAD_PANEL_TASK_RUN");
        if (string.IsNullOrWhiteSpace(run)) return;

        int exitCode = 0;
        try
        {
            // Romestead is a GUI executable. Its child streams are pipes, without a console code page.
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
            RomesteadBot.PanelTaskWorker.Run(["panel-task", run]);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException());
            exitCode = 1;
        }
        Environment.Exit(exitCode);
    }
}
#endif
