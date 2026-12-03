using System.Diagnostics;

namespace SteamBus.Tests;

// Steam runs under `bwrap --die-with-parent`, which asks for SIGKILL when its parent goes.
// For Linux the parent is the thread that started it, so `setpriv --pdeathsig KILL` stands in.
public class ProcessLauncherTests
{
  static Process DiesWithParent() => new()
  {
    StartInfo = new ProcessStartInfo("setpriv", "--pdeathsig KILL sleep 30") { UseShellExecute = false },
  };

  // Starts the process on a thread that exits once the child has set its signal
  static void StartOnShortLivedThread(Process process, Action<Process> start)
  {
    var thread = new Thread(() =>
    {
      start(process);
      Thread.Sleep(300);
    });
    thread.Start();
    thread.Join();
  }

  [Test]
  public void AChildStartedOnAThreadThatExitsIsKilled()
  {
    using var process = DiesWithParent();
    StartOnShortLivedThread(process, p => p.Start());

    Assert.That(process.WaitForExit(5000), Is.True);
    Assert.That(process.ExitCode, Is.EqualTo(137), "SIGKILL, as the Steam client saw");
  }

  [Test]
  public void TheLauncherKeepsTheChildAliveWhenTheCallerExits()
  {
    using var process = DiesWithParent();
    StartOnShortLivedThread(process, p => ProcessLauncher.Start(p));

    try
    {
      Assert.That(process.WaitForExit(1000), Is.False, "still running");
    }
    finally
    {
      process.Kill();
      process.WaitForExit();
    }
  }
}
