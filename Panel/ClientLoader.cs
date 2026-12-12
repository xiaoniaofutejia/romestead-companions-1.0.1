using System;

namespace RomesteadPanel;

public static class ClientLoader
{
    public static string OpenForHost()
    {
        var room = StartupHook.HostedGameId;
        if (room == Guid.Empty) return "Host an online world before loading the AI panel.";
        StartupHook.RequestOpen(room);
        return "Opening the AI panel on the host client.";
    }
}
