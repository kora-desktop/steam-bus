using System.Diagnostics;
using System.IO.MemoryMappedFiles;

namespace SteamBus.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public class ClientSharedMemoryTests
{
  string shm = "";
  readonly List<Process> children = [];

  static string Segment(string name) => $"u{ClientSharedMemory.UserId()}-Shm_{name}";

  [SetUp]
  public void SetUp() => shm = Directory.CreateTempSubdirectory("steambus-shm-test-").FullName;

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
    return child;
  }

  [Test]
  public void RemovesSegmentsNoProcessHolds()
  {
    var left = new[] { Create(Segment("1bbb2d49"), 26214416), Create(Segment("2d6b4b7")), Create(Segment("125376fc"), 1040) };

    Assert.That(new ClientSharedMemory(shm).RemoveOrphans(), Is.EqualTo(3));
    Assert.That(left.Where(File.Exists), Is.Empty);
  }

  [Test]
  public void KeepsSegmentsAnotherProcessHasOpen()
  {
    var held = Create(Segment("held"));
    var left = Create(Segment("left"));
    HoldOpen(held);

    Assert.That(new ClientSharedMemory(shm).RemoveOrphans(), Is.EqualTo(1));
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

      Assert.That(new ClientSharedMemory(shm).RemoveOrphans(), Is.Zero);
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

    Assert.That(new ClientSharedMemory(shm).RemoveOrphans(), Is.Zero);
    Assert.That(others.All(File.Exists), Is.True);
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
