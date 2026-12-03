using System.Diagnostics;

namespace SteamBus.Tests.Session;

// What display the Steam client and the dialogs its bootstrapper shows get.
public class DisplayManagerTests
{
  static ProcessStartInfo FromSession()
  {
    var startInfo = new ProcessStartInfo("steam");
    startInfo.EnvironmentVariables["WAYLAND_DISPLAY"] = "wayland-1";
    startInfo.EnvironmentVariables.Remove("GDK_BACKEND");
    return startInfo;
  }

  [Test]
  public void OnTheHeadlessDisplayGtkDialogsCannotReachTheSessionsWayland()
  {
    var startInfo = FromSession();
    DisplayManager.ShowOn(startInfo, headless: true);

    Assert.That(startInfo.EnvironmentVariables["DISPLAY"], Is.EqualTo(":97"));
    Assert.That(startInfo.EnvironmentVariables.ContainsKey("WAYLAND_DISPLAY"), Is.False);
    Assert.That(startInfo.EnvironmentVariables["GDK_BACKEND"], Is.EqualTo("x11"));
  }

  [Test]
  public void WithoutTheHeadlessDisplayTheClientKeepsTheSessions()
  {
    var startInfo = FromSession();
    DisplayManager.ShowOn(startInfo, headless: false);

    Assert.That(startInfo.EnvironmentVariables["DISPLAY"], Is.EqualTo(Environment.GetEnvironmentVariable("DISPLAY") ?? ":0"));
    Assert.That(startInfo.EnvironmentVariables["WAYLAND_DISPLAY"], Is.EqualTo("wayland-1"));
    Assert.That(startInfo.EnvironmentVariables.ContainsKey("GDK_BACKEND"), Is.False);
  }
}
