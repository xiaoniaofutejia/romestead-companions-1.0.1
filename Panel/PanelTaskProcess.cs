using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using RomesteadCompanion;

namespace RomesteadPanel;

internal sealed class PanelTaskProcess : IDisposable
{
#if ROMESTEAD_PUBLIC_MOD
    const string WorkerFile = "RomesteadTaskWorker.dll";
    const string WorkerRunVariable = "ROMESTEAD_PANEL_TASK_RUN";
#endif
    readonly Process _process;
    readonly PanelTaskFiles _files;
    public bool Active => !_process.HasExited;
    public int ExitCode => _process.ExitCode;
    public string LogPath => _files.Run + ".task.log";

    PanelTaskProcess(Process process, PanelTaskFiles files)
    {
        _process = process;
        _files = files;
    }

    public static PanelTaskProcess Start(CompanionRoom room, PanelTaskMode mode, string goal, int limit)
    {
        string directory = CompanionProfile.RunFolder(room.Character);
        Directory.CreateDirectory(directory);
        var files = new PanelTaskFiles(Path.Combine(directory, $"task-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"));
        var config = new PanelTaskStart(room.Character, room.Port, room.Game, Environment.ProcessId, mode, goal, limit);
#if ROMESTEAD_PUBLIC_MOD
        string worker = Path.Combine(AppContext.BaseDirectory, "RomesteadAI", WorkerFile);
        if (!File.Exists(worker)) throw new FileNotFoundException("找不到随从任务组件。", worker);
        string executable = Path.Combine(AppContext.BaseDirectory, "Romestead.exe");
#else
        string executable = Path.Combine(AppContext.BaseDirectory, "RomesteadAI", "RomesteadBot.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("找不到随从任务组件。", executable);
#endif

        PanelTaskFiles.Write(files.Start, config);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["ROMESTEAD_BOT_SAVE_ROOT"] = CompanionProfile.GameFolder(room.Character);
#if ROMESTEAD_PUBLIC_MOD
        start.Environment["DOTNET_STARTUP_HOOKS"] = worker;
        start.Environment[WorkerRunVariable] = files.Run;
#else
        start.Environment.Remove("DOTNET_STARTUP_HOOKS");
        start.ArgumentList.Add("panel-task");
        start.ArgumentList.Add(files.Run);
#endif

        var process = new Process { StartInfo = start };
        var session = new PanelTaskProcess(process, files);
        var logLock = new object();
        void LogLine(object _, DataReceivedEventArgs args)
        {
            if (args.Data == null) return;
            try
            {
                lock (logLock) File.AppendAllText(session.LogPath, args.Data + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        process.OutputDataReceived += LogLine;
        process.ErrorDataReceived += LogLine;
        try
        {
            if (!process.Start()) throw new IOException("无法启动随从任务进程。");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return session;
        }
        catch
        {
            try
            {
                if (process.Id > 0 && !process.HasExited) session.Stop();
            }
            catch (InvalidOperationException) { }
            finally
            {
                process.Dispose();
                File.Delete(files.Start);
            }
            throw;
        }
    }

    public PanelTaskStatus Read() => PanelTaskFiles.Read<PanelTaskStatus>(_files.Status);
    public void Send(PanelTaskRequest request) => PanelTaskFiles.Write(_files.Request, request);
    public void Stop() => File.WriteAllText(_files.Stop, "");

    public void Dispose()
    {
        try
        {
            if (Active) Stop();
            else
            {
                File.Delete(_files.Start);
                File.Delete(_files.Request);
                File.Delete(_files.Stop);
            }
        }
        finally { _process.Dispose(); }
    }
}

