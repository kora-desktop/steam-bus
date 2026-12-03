using Playtron.Plugin;
using Steam.Config;
using Steam.Session;
using SteamBus.DBus;
using SteamKit2.Authentication;
using Tmds.DBus;
using Xdg.Directories;

namespace SteamBus.Tests.Auth;

// Steam Guard codes sign a user in, so they must never reach the journal.
[TestFixture]
[NonParallelizable]
public class TwoFactorLogTests
{
  const string Code = "QZ7XK";

  DBusSteamClient client = null!;
  TextWriter stdout = null!;
  TextWriter stderr = null!;
  StringWriter captured = null!;

  [SetUp]
  public async Task Start()
  {
    var library = Directory.CreateDirectory(Path.Join(BaseDirectory.DataHome, "steambus-2fa-log-library")).FullName;
    var store = await DepotConfigStore.CreateAsync([library]);
    var tools = await DepotConfigStore.CreateAsync([library]);
    client = new DBusSteamClient(new ObjectPath("/test/steam"), store, tools, new DisplayManager(startHeadless: false), new QrSignInTests.OfflineNetwork());

    stdout = Console.Out;
    stderr = Console.Error;
    captured = new StringWriter();
    var both = TextWriter.Synchronized(captured);
    Console.SetOut(both);
    Console.SetError(both);
  }

  [TearDown]
  public void Stop()
  {
    Console.SetOut(stdout);
    Console.SetError(stderr);
    captured.Dispose();
  }

  async Task<string> SendWhileWaiting(Func<IAuthenticator, Task<string>> ask)
  {
    var asked = ask(client);
    // The login waits for the code before its first await, so it can be sent right away
    await ((IAuthTwoFactorFlow)client).SendCodeAsync(Code);
    return await asked.WaitAsync(TimeSpan.FromSeconds(10));
  }

  [Test]
  public async Task AuthenticatorCodeIsNotLogged()
  {
    var code = await SendWhileWaiting(auth => auth.GetDeviceCodeAsync(false));

    Assert.That(code, Is.EqualTo(Code));
    var log = captured.ToString();
    Assert.That(log, Does.Contain("Got 2FA code (5 chars)"));
    Assert.That(log, Does.Not.Contain(Code));
  }

  [Test]
  public async Task EmailCodeIsNotLogged()
  {
    var code = await SendWhileWaiting(auth => auth.GetEmailCodeAsync("player@example.com", false));

    Assert.That(code, Is.EqualTo(Code));
    var log = captured.ToString();
    Assert.That(log, Does.Contain("Sending the two-factor code to Steam"));
    Assert.That(log, Does.Not.Contain(Code));
  }
}
