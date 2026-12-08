using System.Runtime.InteropServices;

// Steam's client leaves two 25 MB u<uid>-Shm_* segments in /dev/shm on every run, even after a clean
// `-shutdown`. A client that runs all day never notices, but one started and stopped for each game fills
// /dev/shm until the user's tmpfs quota is reached, and from then on every client start dies of SIGBUS.
public class ClientSharedMemory
{
    // Tests point this at a scratch directory, so they never touch the real segments
    internal static string DefaultDirectory = "/dev/shm";

    readonly string directory;
    readonly string procDirectory;
    readonly string prefix;
    readonly uint uid;

    public ClientSharedMemory(string? directory = null, string procDirectory = "/proc")
    {
        this.directory = directory ?? DefaultDirectory;
        this.procDirectory = procDirectory;
        uid = getuid();
        prefix = $"u{uid}-Shm_";
    }

    // Removes this user's client segments that no live process has open or mapped, and returns how many.
    // A segment is matched by device and inode, so a process in another mount namespace, such as a game in
    // Steam's container, still holds its segments.
    public virtual int RemoveOrphans()
    {
        // Listed before the scan: a segment made after it is not a candidate, one made before it is open
        // or mapped by its maker by the time the scan reads that process.
        var candidates = new List<(string Path, FileId Id, long Size)>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, prefix + "*"))
            {
                if (Stat(path, follow: false) is { } stat && stat.Uid == uid) candidates.Add((path, stat.Id, stat.Size));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (candidates.Count == 0) return 0;

        var (held, unreadable) = Scan();
        if (unreadable.Count > 0)
        {
            var names = string.Join(", ", unreadable.Select(p => $"{p.Pid} {p.Name}"));
            Console.WriteLine($"Kept {candidates.Count} Steam client shared memory segments: cannot see what these processes hold: {names}");
            return 0;
        }

        int removed = 0;
        long bytes = 0;
        foreach (var (path, id, size) in candidates)
        {
            if (held.Contains(id)) continue;
            try
            {
                File.Delete(path);
                removed++;
                bytes += size;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        if (removed > 0)
            Console.WriteLine($"Removed {removed} Steam client shared memory segments ({bytes / (1024 * 1024)} MB) no process holds");
        return removed;
    }

    // The segments our processes have mapped or open, and the processes that may hold one but whose maps or
    // fds we cannot read. The kernel hides those of a process that is not dumpable, such as a sandboxed
    // web helper or a game with anti-cheat, so such a process counts unless it is clearly not Steam's.
    // Another user's processes are not read: Steam, its web helper and its games run as the segments' owner.
    (HashSet<FileId> Held, List<ProcessInfo> Unreadable) Scan()
    {
        var held = new HashSet<FileId>();
        var unreadable = new List<ProcessInfo>();
        List<ProcessInfo> processes;
        try
        {
            processes = Directory.EnumerateDirectories(procDirectory)
                .Select(d => int.TryParse(Path.GetFileName(d), out var pid) ? Read(pid) : null)
                .OfType<ProcessInfo>().ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (held, [new ProcessInfo(0, "(process list)", 0, 0, false, "", "")]);
        }

        var byPid = processes.ToDictionary(p => p.Pid);
        var ourGroup = ReadText(Path.Join(procDirectory, "self", "cgroup"));
        // What started SteamBus, such as a sandbox around it, holds none of Steam's segments
        var ancestors = new HashSet<int>();
        for (var p = byPid.GetValueOrDefault(Environment.ProcessId); p != null && ancestors.Add(p.ParentPid); p = byPid.GetValueOrDefault(p.ParentPid)) { }
        foreach (var process in processes)
        {
            if (process.Uid != uid) continue;

            // A process whose main thread has exited shows as a zombie with empty maps and fds, while its other
            // threads still hold its memory and files. Only a zombie with no live thread holds nothing.
            var dir = Path.Join(procDirectory, process.Pid.ToString());
            var readable = true;
            foreach (var task in process.Zombie ? LiveThreads(dir) : new[] { dir })
                readable &= ReadHeld(task, held);

            if (!readable && !ancestors.Contains(process.Pid) && MayBeSteams(process, byPid, ourGroup)) unreadable.Add(process);
        }

        return (held, unreadable);
    }

    static IEnumerable<string> LiveThreads(string process)
    {
        try
        {
            return Directory.EnumerateDirectories(Path.Join(process, "task"))
                .Where(task => ReadText(Path.Join(task, "status")) is { } status && !IsZombie(status)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // Adds what the process or thread at dir has mapped or open, false when the kernel refuses to say
    bool ReadHeld(string dir, HashSet<FileId> held)
    {
        var readable = true;
        try
        {
            foreach (var line in File.ReadLines(Path.Join(dir, "maps")))
            {
                if (MappedFile(line) is { } id) held.Add(id);
            }
        }
        catch (UnauthorizedAccessException) { readable = false; }
        catch (IOException) { }

        try
        {
            foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Join(dir, "fd")))
            {
                if (OpenSegment(fd) is { } id) held.Add(id);
            }
        }
        catch (UnauthorizedAccessException) { readable = false; }
        catch (IOException) { }

        return readable;
    }

    static bool IsZombie(string status) =>
        status.Split('\n').FirstOrDefault(l => l.StartsWith("State:"))?.Split((char[])['\t', ' '], StringSplitOptions.RemoveEmptyEntries) is [_, "Z" or "X", ..];

    // Steam's processes and games run in SteamBus's own cgroup on GameOS, and their command lines name Steam,
    // which a game's does through its steamapps path. A process counts when it or a parent does either.
    static bool MayBeSteams(ProcessInfo process, Dictionary<int, ProcessInfo> byPid, string? ourGroup)
    {
        var seen = new HashSet<int>();
        for (ProcessInfo? p = process; p != null && seen.Add(p.Pid); p = byPid.GetValueOrDefault(p.ParentPid))
        {
            if (ourGroup != null && p.Group == ourGroup) return true;
            if (p.Name.Contains("steam", StringComparison.OrdinalIgnoreCase) ||
                p.CommandLine.Contains("steam", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // status, comm, cmdline and cgroup stay readable for a process that is not dumpable
    ProcessInfo? Read(int pid)
    {
        var dir = Path.Join(procDirectory, pid.ToString());
        if (ReadText(Path.Join(dir, "status")) is not { } status) return null;
        uint? realUid = null;
        int parent = 0;
        foreach (var line in status.Split('\n'))
        {
            var fields = line.Split((char[])['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            if (fields[0] == "Uid:" && uint.TryParse(fields[1], out var u)) realUid = u;
            else if (fields[0] == "PPid:") int.TryParse(fields[1], out parent);
        }
        if (realUid is not { } owner) return null;
        var zombie = IsZombie(status);
        var name = ReadText(Path.Join(dir, "comm"))?.Trim() ?? "";
        var commandLine = ReadText(Path.Join(dir, "cmdline"))?.Replace('\0', ' ') ?? "";
        return new ProcessInfo(pid, name, parent, owner, zombie, commandLine, ReadText(Path.Join(dir, "cgroup")) ?? "");
    }

    static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Only an fd whose target is named like a segment is looked at. Reading the link touches no filesystem,
    // and the stat uses cached attributes, so a dead network or FUSE mount cannot stall a client start.
    FileId? OpenSegment(string fd)
    {
        string? target;
        try
        {
            target = new FileInfo(fd).LinkTarget;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (target == null || !Path.GetFileName(target).StartsWith(prefix, StringComparison.Ordinal)) return null;
        return Stat(fd, follow: true)?.Id;
    }

    // A line of /proc/<pid>/maps: address, permissions, offset, device as hex major:minor, inode, path
    internal static FileId? MappedFile(string line)
    {
        var fields = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5) return null;
        var device = fields[3].Split(':');
        if (device.Length != 2 ||
            !uint.TryParse(device[0], System.Globalization.NumberStyles.HexNumber, null, out var major) ||
            !uint.TryParse(device[1], System.Globalization.NumberStyles.HexNumber, null, out var minor) ||
            !ulong.TryParse(fields[4], out var inode) || inode == 0)
            return null;
        return new FileId(major, minor, inode);
    }

    internal readonly record struct FileId(uint Major, uint Minor, ulong Inode);

    internal readonly record struct FileStat(FileId Id, uint Uid, long Size);

    internal record ProcessInfo(int Pid, string Name, int ParentPid, uint Uid, bool Zombie, string CommandLine, string Group);

    const int AT_FDCWD = -100;
    const int AT_SYMLINK_NOFOLLOW = 0x100;
    const int AT_STATX_DONT_SYNC = 0x4000;
    const uint STATX_UID = 0x8;
    const uint STATX_INO = 0x100;
    const uint STATX_SIZE = 0x200;

    // statx's buffer has the same layout on every architecture, unlike stat's
    internal static FileStat? Stat(string path, bool follow)
    {
        var buffer = new byte[256];
        var flags = AT_STATX_DONT_SYNC | (follow ? 0 : AT_SYMLINK_NOFOLLOW);
        if (statx(AT_FDCWD, path, flags, STATX_UID | STATX_INO | STATX_SIZE, buffer) != 0) return null;
        var uid = BitConverter.ToUInt32(buffer, 20);
        var inode = BitConverter.ToUInt64(buffer, 32);
        var size = BitConverter.ToInt64(buffer, 40);
        var major = BitConverter.ToUInt32(buffer, 136);
        var minor = BitConverter.ToUInt32(buffer, 140);
        return new FileStat(new FileId(major, minor, inode), uid, size);
    }

    internal static uint UserId() => getuid();

    [DllImport("libc", SetLastError = true)]
    static extern int statx(int dirfd, string pathname, int flags, uint mask, [Out] byte[] statxbuf);

    [DllImport("libc")]
    static extern uint getuid();
}
