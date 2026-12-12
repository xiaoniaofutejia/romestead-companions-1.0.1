using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using CandideCreator.Shared.Serialization;
using Shared.Models.Player;
using LiteNetLib;
using LiteNetLib.Utils;
using RomesteadCompanion;

namespace RomesteadBot;

record ExplorationCheckpoint(Guid WorldId, Guid? GameId, int WorldSeed, NavigationArea[] Areas, string? CharacterSha256 = null,
    PlaySite[]? KnownSites = null, PlayTaskMemory? TaskMemory = null);

/// <summary>
/// 存档读写：把游戏自带的序列化器包一层，供 Bot 构造登录载荷
/// </summary>
public static class SaveIo
{
#if ROMESTEAD_PUBLIC_MOD
    public static string GameDir => AppContext.BaseDirectory;
#else
    public const string GameDir = @"E:\SteamLibrary\steamapps\common\romestead";
#endif
    static readonly string GameSaveRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Romestead", "EA", "profiles");
    public static string SaveRoot { get; } = ResolveSaveRoot();
    static bool _panelCompanionProfile;

    internal static void UsePanelCompanionProfile(string character)
    {
        // The native companion and its task worker share only their dedicated clone.
        if (!string.Equals(SaveRoot, CompanionProfile.GameFolder(character), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("任务必须使用该随从的独立档案。");
        _panelCompanionProfile = true;
    }

    static string ResolveSaveRoot()
    {
        var configured = Environment.GetEnvironmentVariable("ROMESTEAD_BOT_SAVE_ROOT");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);

        return Path.Combine(GameSaveRoot, "1");
    }

    static CandideReflection _reflection;
    static CandideDeserializer _deserializer;

    public static CandideReflection Reflection
    {
        get
        {
            if (_reflection == null)
            {
                _reflection = new CandideReflection();
                // 游戏本体只自动注册 CandideCreator.Shared，业务模型在 Shared 里
                _reflection.Register(typeof(PlayerCharacterSaveModel).Assembly);
            }
            return _reflection;
        }
    }

    static CandideDeserializer Deserializer =>
        _deserializer ??= new CandideDeserializer(null, null);

    internal static bool IsIsolatedRoot
    {
        get
        {
            if (_panelCompanionProfile) return true;
            var relative = Path.GetRelativePath(GameSaveRoot, SaveRoot);
            return Path.IsPathRooted(relative) || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }

    static string CharacterPath(string role)
    {
        if (string.IsNullOrWhiteSpace(role) || role.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || role is "." or ".." || role.EndsWith('.') || role.EndsWith(' '))
            throw new ArgumentException("角色名不能包含文件路径。", nameof(role));
        return Path.Combine(SaveRoot, "characters", role + ".char");
    }

    internal static bool HasCheckpoint(string role)
        => IsIsolatedRoot && File.Exists(CharacterPath(role) + ".checkpoint-bak");

    internal static byte[] CharacterDigest(string role)
    {
        using var source = File.OpenRead(CharacterPath(role));
        return SHA256.HashData(source);
    }

    internal static ExplorationCheckpoint? ReadNavigation(string role, byte[] digest, Guid worldId, Guid? gameId, int seed)
    {
        if (!IsIsolatedRoot) return null;
        try
        {
            using var source = new FileStream(CharacterPath(role) + ".navigation.json", FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            var saved = JsonSerializer.Deserialize<ExplorationCheckpoint>(source, PlayJson.Options);
            return saved != null && saved.WorldId == worldId && saved.GameId == gameId && saved.WorldSeed == seed
                && saved.CharacterSha256 == Convert.ToHexString(digest) ? saved : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.WriteLine("[存档] 探索记录不可读，使用当前游戏观测继续探索。");
            return null;
        }
    }

    /// <summary>校验后原子替换测试角色存档，保留上一次角色存档。</summary>
    internal static (byte[] Digest, bool NavigationSaved) Checkpoint(string role, PlayerCharacterSaveModel save,
        byte[] expected, ExplorationCheckpoint navigation)
    {
        if (!IsIsolatedRoot)
            throw new InvalidOperationException("检查点需使用 ROMESTEAD_BOT_SAVE_ROOT 指向独立测试档。");

        var path = CharacterPath(role);
        var staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                new CandideSerializer().Serialize(Reflection, stream, save, true);
                stream.Flush(flushToDisk: true);
            }

            byte[] digest;
            using (var stream = File.OpenRead(staged))
            {
                var check = new CandideDeserializer(null, null).Deserialize<PlayerCharacterSaveModel>(Reflection, stream, leaveOpen: true);
                if (check?.CharacterModel == null || check.CharacterModel.EntityId != save.CharacterModel.EntityId
                    || check.CharacterModel.Position != save.CharacterModel.Position
                    || check.Inventory?.Length != save.Inventory.Length
                    || check.Equipment?.Length != save.Equipment.Length
                    || check.SecondaryEquipment?.Length != save.SecondaryEquipment.Length)
                    throw new InvalidDataException("检查点回读校验失败。");
                stream.Position = 0;
                digest = SHA256.HashData(stream);
            }

            using var guard = new FileStream(path + ".checkpoint.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
            if (!CharacterDigest(role).AsSpan().SequenceEqual(expected))
                throw new IOException("角色档在会话期间被其它进程修改，检查点未写入。");

            File.Replace(staged, path, path + ".checkpoint-bak");
            return (digest, TryWriteNavigation(path, navigation with { CharacterSha256 = Convert.ToHexString(digest) }));
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    static bool TryWriteNavigation(string characterPath, ExplorationCheckpoint memory)
    {
        string destination = characterPath + ".navigation.json";
        string staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, memory, PlayJson.Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(staged, destination, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[存档] 探索记录写入失败。{error.Message}");
            return false;
        }
        finally
        {
            try { File.Delete(staged); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>读角色存档</summary>
    public static PlayerCharacterSaveModel LoadCharacter(string name)
    {
        var path = CharacterPath(name);
        if (!File.Exists(path))
            throw new FileNotFoundException("角色存档不存在: " + path);
        using var fs = File.OpenRead(path);
        var save = Deserializer.Deserialize<PlayerCharacterSaveModel>(Reflection, fs);
        if (save?.CharacterModel == null)
            throw new InvalidDataException("角色存档解析为空: " + name);
        return save;
    }

    /// <summary>写角色存档（先备份现有文件）</summary>
    public static void SaveCharacter(string name, PlayerCharacterSaveModel save)
    {
        var path = CharacterPath(name);
        if (File.Exists(path))
        {
            var bak = path + ".bot-bak";
            if (!File.Exists(bak)) File.Copy(path, bak);
        }
        using var fs = File.Create(path);
        _deserializer = _deserializer ?? new CandideDeserializer(null, null);
        var ser = new CandideSerializer();
        ser.Serialize(Reflection, fs, save, false);
    }

    public static string[] ListCharacters()
    {
        var dir = Path.Combine(SaveRoot, "characters");
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        var list = new System.Collections.Generic.List<string>();
        foreach (var f in Directory.GetFiles(dir, "*.char"))
            list.Add(Path.GetFileNameWithoutExtension(f));
        return list.ToArray();
    }

    internal static void CreateTestCharacter(string role, PlayerCharacterSaveModel save)
    {
        if (!IsIsolatedRoot) throw new InvalidOperationException("新测试角色需使用独立存档目录。");
        var path = CharacterPath(role);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                new CandideSerializer().Serialize(Reflection, stream, save, leaveOpen: true);
                stream.Flush(flushToDisk: true);
            }
            File.Move(staged, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }
}
