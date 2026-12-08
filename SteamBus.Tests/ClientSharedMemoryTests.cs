using System.Diagnostics;
using System.IO.MemoryMappedFiles;

namespace SteamBus.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public class ClientSharedMemoryTests
{
  string shm = "";
  string proc = "";
  readonly List<Process> children = [];

  static string Segment(string name) => $"u{ClientSharedMemory.UserId()}-Shm_{name}";

  [SetUp]
  public void SetUp()
  {
    shm = Directory.CreateTempSubdirectory("steambus-shm-test-").FullName;
    // Only the test and its children: what other processes on this machine hold must not change a result
    proc = Directory.CreateTempSubdirectory("steambus-proc-test-").FullName;
    File.CreateSymbolicLink(Path.Join(proc, "self"), "/proc/self");
    See(Environment.ProcessId);
  }

  void See(int pid) => File.CreateSymbolicLink(Path.Join(proc, pid.ToString()), $"/proc/{pid}");

  ClientSharedMemory Memory() => new(shm, proc);

  [TearDown]
  public void TearDown()
  {
    foreach (var child in children)
    {
      if (!child.HasExited) child.Kill();
      child.WaitForExit();
      child.Dispose();
    }
    children.Clear();
    Directory.Delete(shm, recursive: true);
    Directory.Delete(proc, recursive: true);
  }

  string Create(string name, int size = 4096)
  {
    var path = Path.Join(shm, name);
    using var file = File.Create(path);
    file.SetLength(size);
    return path;
  }

  // A child that keeps the file open the way the client keeps a segment it is using
  Process HoldOpen(string path)
  {
    var child = Process.Start(new ProcessStartInfo("sh", ["-c", "exec 3<\"$1\"; echo ready; exec sleep 60", "sh", path])
    {
      RedirectStandardOutput = true,
    })!;
    children.Add(child);
    Assert.That(child.StandardOutput.ReadLine(), Is.EqualTo("ready"));
    See(child.Id);
    return child;
  }

  [Test]
  public void RemovesSegmentsNoProcessHolds()
  {
    var left = new[] { Create(Segment("1bbb2d49"), 26214416), Create(Segment("2d6b4b7")), Create(Segment("125376fc"), 1040) };

    Assert.That(Memory().RemoveOrphans(), Is.EqualTo(3));
    Assert.That(left.Where(File.Exists), Is.Empty);
  }

  [Test]
  public void KeepsSegmentsAnotherProcessHasOpen()
  {
    var held = Create(Segment("held"));
    var left = Create(Segment("left"));
    HoldOpen(held);

    Assert.That(Memory().RemoveOrphans(), Is.EqualTo(1));
    Assert.That(File.Exists(held), Is.True, "a segment a live process has open is in use");
    Assert.That(File.Exists(left), Is.False);
  }

  [Test]
  public void KeepsSegmentsThatAreOnlyMapped()
  {
    var mapped = Create(Segment("mapped"));
    MemoryMappedViewAccessor view;
    using (var stream = new FileStream(mapped, FileMode.Open, FileAccess.Read))
    using (var file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false))
      view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

    using (view)
    {
      // The client maps a segment and closes it, only the mapping keeps it in use
      var id = ClientSharedMemory.Stat(mapped, follow: false)!.Value.Id;
      var openIds = Directory.EnumerateFileSystemEntries("/proc/self/fd").Select(fd => ClientSharedMemory.Stat(fd, follow: true)?.Id);
      Assert.That(openIds, Does.Not.Contain(id), "the test must hold the segment by its mapping only");

      Assert.That(Memory().RemoveOrphans(), Is.Zero);
      Assert.That(File.Exists(mapped), Is.True);
    }
  }

  [Test]
  public void LeavesOtherFilesAlone()
  {
    var others = new[]
    {
      Create($"u{ClientSharedMemory.UserId()}-ValveIPCSharedObj-Steam"),
      Create($"u{ClientSharedMemory.UserId() + 1}-Shm_1bbb2d49"),
      Create("libpod_lock"),
      Create(".com.valvesoftware.Steam.8f5Dbf"),
    };

    Assert.That(Memory().RemoveOrphans(), Is.Zero);
    Assert.That(others.All(File.Exists), Is.True);
  }

  // A process as /proc shows one that is not dumpable: status, comm, cmdline and cgroup can be read, maps
  // and fd cannot. A directory stands in for maps, since reading one is refused even to root.
  void Unreadable(int pid, string name, string commandLine, string group, int parent = 1, uint? uid = null, string state = "S")
  {
    var dir = Directory.CreateDirectory(Path.Join(proc, pid.ToString())).FullName;
    var owner = uid ?? ClientSharedMemory.UserId();
    File.WriteAllText(Path.Join(dir, "status"), $"Name:\t{name}\nState:\t{state} (sleeping)\nPPid:\t{parent}\nUid:\t{owner}\t{owner}\t{owner}\t{owner}\n");
    File.WriteAllText(Path.Join(dir, "comm"), name + "\n");
    File.WriteAllText(Path.Join(dir, "cmdline"), commandLine.Replace(' ', '\0') + "\0");
    File.WriteAllText(Path.Join(dir, "cgroup"), group);
    Directory.CreateDirectory(Path.Join(dir, "maps"));
    Directory.CreateDirectory(Path.Join(dir, "fd"));
    if (state == "Z") AddThread(pid, tid: pid, "Z");
  }

  // A thread of a fake process, readable, or refusing reads like one that is not dumpable
  string AddThread(int pid, int tid, string state, bool readable = true)
  {
    var dir = Directory.CreateDirectory(Path.Join(proc, pid.ToString(), "task", tid.ToString())).FullName;
    File.WriteAllText(Path.Join(dir, "status"), $"State:\t{state}\n");
    if (readable) File.WriteAllText(Path.Join(dir, "maps"), "");
    else Directory.CreateDirectory(Path.Join(dir, "maps"));
    Directory.CreateDirectory(Path.Join(dir, "fd"));
    return dir;
  }

  static string OurGroup => File.ReadAllText("/proc/self/cgroup");
  const string OtherGroup = "0::/user.slice/user-1000.slice/user@1000.service/init.scope\n";

  [Test]
  public void KeepsEverySegmentWhileASteamProcessCannotBeRead()
  {
    var left = Create(Segment("1bbb2d49"));
    Unreadable(900001, "steamwebhelper", "/home/u/.local/share/Steam/ubuntu12_64/steamwebhelper --type=zygote", OtherGroup);

    Assert.That(Memory().RemoveOrphans(), Is.Zero);
    Assert.That(File.Exists(left), Is.True, "a process that may be Steam's may hold it");
  }

  [Test]
  public void KeepsEverySegmentWhileAnUnreadableProcessRunsInSteamBusCgroup()
  {
    var left = Create(Segment("1bbb2d49"));
    Unreadable(900001, "GameThread", "Z:\\games\\game.exe", OurGroup);

    Assert.That(Memory().RemoveOrphans(), Is.Zero);
    Assert.That(File.Exists(left), Is.True);
  }

  [Test]
  public void KeepsEverySegmentWhileAnUnreadableChildOfSteamRuns()
  {
    var left = Create(Segment("1bbb2d49"));
    Unreadable(900001, "reaper", "/home/u/.local/share/Steam/ubuntu12_32/reaper SteamLaunch AppId=413150", OtherGroup);
    Unreadable(900002, "anticheat", "C:\\ac\\service.exe", OtherGroup, parent: 900001);

    Assert.That(Memory().RemoveOrphans(), Is.Zero);
    Assert.That(File.Exists(left), Is.True);
  }

  // What a GameOS device runs with no client: the user's service manager and its PAM helper, an ssh
  // session, a zombie in SteamBus's own cgroup and another user's process
  [Test]
  public void CleansWhileOnlyProcessesThatAreNotSteamsCannotBeRead()
  {
    var left = Create(Segment("1bbb2d49"));
    Unreadable(900001, "systemd", "/usr/lib/systemd/systemd --user", OtherGroup);
    Unreadable(900002, "(sd-pam)", "(sd-pam)", OtherGroup, parent: 900001);
    Unreadable(900003, "sshd-session", "sshd-session: u [priv]", "0::/user.slice/user-1000.slice/session-4.scope\n");
    Unreadable(900004, "mangohudctl", "", OurGroup, state: "Z");
    Unreadable(900005, "steam", "steam", OurGroup, uid: ClientSharedMemory.UserId() + 1);

    Assert.That(Memory().RemoveOrphans(), Is.EqualTo(1));
    Assert.That(File.Exists(left), Is.False);
  }

  // A sandbox SteamBus runs in shares its cgroup and is not dumpable, but did not come from Steam
  [Test]
  public void ProcessesThatStartedSteamBusDoNotStopTheCleanup()
  {
    var left = Create(Segment("1bbb2d49"));
    var parent = int.Parse(File.ReadLines("/proc/self/status").First(l => l.StartsWith("PPid:")).Split('\t')[1]);
    Unreadable(parent, "bwrap", "bwrap --unshare-pid -- sh", OurGroup);

    Assert.That(Memory().RemoveOrphans(), Is.EqualTo(1));
    Assert.That(File.Exists(left), Is.False);
  }

  // A process whose main thread has exited is a zombie with empty maps and fds, its other threads run on
  [Test]
  public void KeepsSegmentsTheThreadsOfAZombieLeaderHold()
  {
    var held = Create(Segment("held"));
    var left = Create(Segment("left"));
    Unreadable(900001, "steam", "steam", OtherGroup, state: "Z");
    Directory.Delete(Path.Join(proc, "900001", "maps"));
    File.WriteAllText(Path.Join(proc, "900001", "maps"), "");
    var id = ClientSharedMemory.Stat(held, follow: false)!.Value.Id;
    var thread = AddThread(900001, 900002, "S");
    File.WriteAllText(Path.Join(thread, "maps"), $"7f0000000000-7f0000001000 rw-s 00000000 {id.Major:x2}:{id.Minor:x2} {id.Inode} {held}\n");

    Assert.That(Memory().RemoveOrphans(), Is.EqualTo(1));
    Assert.That(File.Exists(held), Is.True, "a live thread of the process has it mapped");
    Assert.That(File.Exists(left), Is.False);
  }

  [Test]
  public void KeepsEverySegmentWhileTheThreadsOfAZombieLeaderCannotBeRead()
  {
    var left = Create(Segment("1bbb2d49"));
    Unreadable(900001, "GameThread", "Z:\\games\\game.exe", OurGroup, state: "Z");
    AddThread(900001, 900002, "S", readable: false);

    Assert.That(Memory().RemoveOrphans(), Is.Zero);
    Assert.That(File.Exists(left), Is.True);
  }

  [TestCase("7fd6cb581000-7fd6cb599000 rw-s 00000000 00:1a 4711                       /dev/shm/u1000-Shm_c9edbd50", 0u, 0x1au, 4711ul)]
  [TestCase("7fbf20454000-7fbf20474000 rw-s 00000000 00:1a 815 /dev/shm/.com.valvesoftware.Steam.shr1Zn (deleted)", 0u, 0x1au, 815ul)]
  [TestCase("7f0000000000-7f0000001000 r--p 00000000 103:02 2621 /usr/lib/a b.so", 0x103u, 2u, 2621ul)]
  public void ReadsTheDeviceAndInodeOfAMapping(string line, uint major, uint minor, ulong inode)
  {
    Assert.That(ClientSharedMemory.MappedFile(line), Is.EqualTo(new ClientSharedMemory.FileId(major, minor, inode)));
  }

  [TestCase("7ffd6a5e7000-7ffd6a608000 rw-p 00000000 00:00 0                          [stack]")]
  [TestCase("7f0000000000-7f0000001000 rw-p 00000000 00:00 0")]
  [TestCase("")]
  public void AnonymousMappingsHoldNoFile(string line)
  {
    Assert.That(ClientSharedMemory.MappedFile(line), Is.Null);
  }
}
