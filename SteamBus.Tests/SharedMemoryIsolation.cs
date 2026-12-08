// Outside any namespace, so it covers every test: a client started or stopped by a test cleans this
// directory instead of the real /dev/shm.
[SetUpFixture]
public sealed class SharedMemoryIsolation
{
  string? saved;
  string? scratch;

  [OneTimeSetUp]
  public void Isolate()
  {
    saved = ClientSharedMemory.DefaultDirectory;
    scratch = Directory.CreateTempSubdirectory("steambus-shm-").FullName;
    ClientSharedMemory.DefaultDirectory = scratch;
  }

  [OneTimeTearDown]
  public void Restore()
  {
    if (saved != null) ClientSharedMemory.DefaultDirectory = saved;
    if (scratch != null) Directory.Delete(scratch, recursive: true);
  }
}
