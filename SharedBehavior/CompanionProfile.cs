#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RomesteadCompanion;

internal static class CompanionProfile
{
    static byte[] Identity(string character) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(character).ToUpperInvariant()));

    public static int Number(string character) =>
        1000000 + (BitConverter.ToInt32(Identity(character)) & 0x0FFFFFFF);

    public static string RunFolder(string character) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RomesteadBot", "guards",
        Convert.ToHexString(Identity(character))[..16]);

    public static string GameFolder(string character) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Romestead", "EA", "profiles",
        Number(character).ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static FileStream Lock(string character)
    {
        string folder = RunFolder(character);
        Directory.CreateDirectory(folder);
        return new FileStream(Path.Combine(folder, "session.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
    }
}

