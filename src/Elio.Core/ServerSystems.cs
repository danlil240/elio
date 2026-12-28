namespace Elio.Core;

/// <summary>What kind of system a server runs, as far as it matters for how its screen can be shown.</summary>
public enum ServerSystem
{
    Unknown,
    Mac,
    Windows,

    /// <summary>Linux, a BSD or another Unix.</summary>
    Unix,
}

/// <summary>The system that was found on one server, and where that server was then.</summary>
internal sealed class ServerSystemEntry
{
    public string System { get; set; } = string.Empty;
    public string Place { get; set; } = string.Empty;
}

internal sealed class ServerSystemsFile : IVersionedFile
{
    public const int CurrentVersion = 1;

    public int SchemaVersion { get; set; } = CurrentVersion;
    int IVersionedFile.SupportedVersion => CurrentVersion;

    public Dictionary<string, ServerSystemEntry> Servers { get; set; } = [];
}

/// <summary>
/// Remembers which system each saved server runs, so that its menu offers only what can work there. It is learned when
/// a server is connected to and kept on this computer. A server that has moved to another address is a stranger again.
/// </summary>
/// <param name="file">Where it is kept. A file that is missing or cannot be read knows no server.</param>
public sealed class ServerSystems(string file)
{
    /// <summary>What a server is asked, in a form that any shell understands.</summary>
    public const string Command = "uname -s";

    private readonly object _gate = new();
    private readonly JsonFileStore<ServerSystemsFile> _store = new(file, CoreJsonContext.Default.ServerSystemsFile);
    private ServerSystemsFile? _data;
    private bool _readOnly;

    public static ServerSystems Shared { get; } = new(Path.Combine(ElioPaths.DataDirectory, "server-systems.json"));

    /// <summary>What the answer to <see cref="Command"/> says. Anything that is not the name of a known system says nothing.</summary>
    public static ServerSystem Read(string? answer)
    {
        // The last line: a server may greet, and a device sends what a command warns of along with what it answers.
        string name = (answer ?? string.Empty).Trim().Split('\n')[^1].Trim();
        if (name == "Darwin") return ServerSystem.Mac;
        if (name.StartsWith("MINGW", StringComparison.Ordinal) || name.StartsWith("MSYS_", StringComparison.Ordinal) || name.StartsWith("CYGWIN_", StringComparison.Ordinal)) return ServerSystem.Windows;
        return name is "Linux" or "FreeBSD" or "OpenBSD" or "NetBSD" or "DragonFly" or "SunOS" or "AIX" ? ServerSystem.Unix : ServerSystem.Unknown;
    }

    public ServerSystem Of(HostEntry host)
    {
        lock (_gate)
        {
            return Load().Servers.TryGetValue(Key(host), out ServerSystemEntry? entry) && entry?.Place == Place(host) && Enum.TryParse(entry.System, out ServerSystem system) && Enum.IsDefined(system)
                ? system
                : ServerSystem.Unknown;
        }
    }

    /// <summary>Notes what a server runs. That it did not say changes nothing.</summary>
    /// <param name="saved">The servers there are. What is known of any other is let go of.</param>
    public void Learn(HostEntry host, ServerSystem system, IEnumerable<HostEntry> saved)
    {
        if (system == ServerSystem.Unknown) return;

        HashSet<string> keep = [.. saved.Select(Key)];
        if (!keep.Contains(Key(host))) return;
        lock (_gate)
        {
            if (Of(host) == system) return;

            ServerSystemsFile data = Load();
            foreach (string gone in data.Servers.Keys.Where(key => !keep.Contains(key)).ToList()) data.Servers.Remove(gone);
            data.Servers[Key(host)] = new ServerSystemEntry { System = system.ToString(), Place = Place(host) };
            if (_readOnly) return;

            try
            {
                _store.Save(data);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Known until Elio is closed, and learned again with the next connection.
            }
        }
    }

    private static string Key(HostEntry host) => host.Id.ToString("N");

    private static string Place(HostEntry host) => $"{host.Address}:{host.Port}";

    // Called with the gate held.
    private ServerSystemsFile Load()
    {
        if (_data is not null) return _data;

        try
        {
            _data = _store.Load();
        }
        catch (NewerFileException)
        {
            _data = new ServerSystemsFile();
            _readOnly = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _data = new ServerSystemsFile();
        }

        _data.Servers ??= [];
        return _data;
    }
}
