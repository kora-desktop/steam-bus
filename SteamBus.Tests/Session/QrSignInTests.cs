using System.Reflection;
using System.Security.Cryptography;
using Playtron.Plugin;
using Steam.Config;
using Steam.Session;
using SteamBus.DBus;
using SteamBus.Tests.Session;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Discovery;
using Tmds.DBus;
using Xdg.Directories;
using static SteamBus.Tests.Session.SessionHarness;

namespace SteamBus.Tests.Auth;

// The QR code on Play's Steam page always has a live sign-in behind it, whatever the password form does.
[TestFixture]
[NonParallelizable]
public class QrSignInTests
{
  FakeCmServer server = null!;
  ScriptedSteam steam = null!;
  DBusSteamClient client = null!;
  readonly List<SteamSession> sessions = [];
  readonly List<string> codes = [];
  readonly List<string> errors = [];

  [SetUp]
  public async Task Start()
  {
    // NUnit reuses one fixture instance for every test
    sessions.Clear();
    codes.Clear();
    errors.Clear();
    server = new FakeCmServer();
    steam = new ScriptedSteam();
    var library = Directory.CreateDirectory(Path.Join(BaseDirectory.DataHome, "steambus-qr-library")).FullName;
    var store = await DepotConfigStore.CreateAsync([library]);
    var tools = await DepotConfigStore.CreateAsync([library]);
    var servers = new MemoryServerListProvider();
    await servers.UpdateServerListAsync([ServerRecord.CreateSocketServer(server.EndPoint)]);
    var configuration = SteamConfiguration.Create(config => config
      .WithProtocolTypes(ProtocolTypes.Tcp)
      .WithDirectoryFetch(false)
      .WithServerListProvider(servers)
      .WithConnectionTimeout(TimeSpan.FromSeconds(1)));

    client = new DBusSteamClient(new ObjectPath("/test/steam"), store, tools, new DisplayManager(startHeadless: false), new OfflineNetwork());
    Set("isOnline", true);
    // A sign-in would otherwise start the Steam client to sync its tokens
    Set("isSteamClientEnabled", false);
    client.NewSession = (login, guard) =>
    {
      var session = new SteamSession(login, store, guard, client, configuration, Fast) { SignIn = steam };
      lock (sessions) sessions.Add(session);
      return session;
    };
    client.OnQrCodeUpdated += code => { lock (codes) codes.Add(code); };
    client.OnAuthError += error => { lock (errors) errors.Add(error); };
  }

  [TearDown]
  public async Task Stop()
  {
    foreach (var session in Sessions())
      session.Dispose();
    server.Dispose();
    await Task.CompletedTask;
  }

  void Set(string field, object value) =>
    typeof(DBusSteamClient).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, value);

  SteamSession[] Sessions() { lock (sessions) return [.. sessions]; }
  string[] Codes() { lock (codes) return [.. codes]; }
  string[] Errors() { lock (errors) return [.. errors]; }

  async Task<string> Encrypted(string password)
  {
    var (_, pem) = await ((IAuthCryptography)client).GetPublicKeyAsync();
    using var rsa = RSA.Create();
    rsa.ImportFromPem(pem);
    return Convert.ToBase64String(rsa.Encrypt(System.Text.Encoding.UTF8.GetBytes(password), RSAEncryptionPadding.OaepSHA256));
  }

  async Task<int> Status() => (int)await ((IUser)client).GetAsync("Status");

  // Steam answers the logon a finished sign-in sends, and the account is linked.
  async Task AnswerLogon(SteamSession session, int logonsBefore)
  {
    await WaitUntil(() => server.Logons > logonsBefore, "the signed-in session sends its logon");
    session.SteamClient.PostCallback(LoggedOn(EResult.OK));
    await WaitUntil(() => session.IsLoggedOn, "the session is logged on");
  }

  [Test, Timeout(60000)]
  public async Task QrApprovedAfterAWrongPasswordLinks()
  {
    await ((IAuthQrFlow)client).BeginAsync();
    await WaitUntil(() => Codes().Contains("qr-1"), "the first QR code is shown");

    steam.NextPassword = new AuthenticationException("Authentication failed with result InvalidPassword", EResult.InvalidPassword);
    await ((IAuthPasswordFlow)client).LoginAsync("tester", await Encrypted("wrong"));

    Assert.That(Errors(), Is.EqualTo(new[] { DbusErrors.InvalidPassword }));
    await WaitUntil(() => Codes().Contains("qr-2"), "a new QR code replaces the dead one");
    Assert.That(Codes(), Is.EqualTo(new[] { "qr-1", "", "qr-2" }), "the dead code is withdrawn before the new one");
    Assert.That(steam.Qr[0].Cancelled, Is.True, "the password attempt ended the first QR sign-in");

    var logons = server.Logons;
    steam.Qr[1].Approve("tester");
    await AnswerLogon(Sessions()[^1], logons);
    Assert.That(await Status(), Is.EqualTo((int)PluginProviderStatus.Authorized));
  }

  [Test, Timeout(60000)]
  public async Task ExpiredQrIsReplacedWithANewOne()
  {
    await ((IAuthQrFlow)client).BeginAsync();
    await WaitUntil(() => Codes().Contains("qr-1"), "the first QR code is shown");

    steam.Qr[0].Expire();

    await WaitUntil(() => Codes().Contains("qr-2"), "a new QR code is shown");
    Assert.That(Codes(), Is.EqualTo(new[] { "qr-1", "", "qr-2" }));
    Assert.That(Errors(), Is.Empty, "an expired code is not a failed sign-in");
  }

  [Test, Timeout(60000)]
  public async Task PasswordSignInCancelsThePendingQr()
  {
    await ((IAuthQrFlow)client).BeginAsync();
    await WaitUntil(() => Codes().Contains("qr-1"), "the first QR code is shown");

    var logons = server.Logons;
    var login = ((IAuthPasswordFlow)client).LoginAsync("tester", await Encrypted("right"));
    await WaitUntil(() => Sessions().Length == 2, "the password sign-in has its session");
    await AnswerLogon(Sessions()[1], logons);
    await login.WaitAsync(TimeSpan.FromSeconds(10));

    Assert.That(steam.Qr[0].Cancelled, Is.True);
    await Holds(() => Sessions().Length == 2 && steam.Qr.Count == 1, "no new QR sign-in starts", 1);
    Assert.That(Codes(), Is.EqualTo(new[] { "qr-1", "" }));
    Assert.That(Errors(), Is.Empty);
    Assert.That(await Status(), Is.EqualTo((int)PluginProviderStatus.Authorized));
  }

  [Test, Timeout(60000)]
  public async Task SteamGuardCodeSentMidWaitLinks()
  {
    await ((IAuthQrFlow)client).BeginAsync();
    await WaitUntil(() => Codes().Contains("qr-1"), "the first QR code is shown");

    steam.NeedsGuardCode = true;
    var logons = server.Logons;
    var login = ((IAuthPasswordFlow)client).LoginAsync("tester", await Encrypted("right"));
    await WaitUntil(() => steam.WaitingForGuardCode, "the sign-in waits for a Steam Guard code");
    await ((IAuthTwoFactorFlow)client).SendCodeAsync("AB3CD");

    await AnswerLogon(Sessions()[1], logons);
    await login.WaitAsync(TimeSpan.FromSeconds(10));
    Assert.That(steam.GuardCode, Is.EqualTo("AB3CD"));
    Assert.That(Errors(), Is.Empty);
    Assert.That(await Status(), Is.EqualTo((int)PluginProviderStatus.Authorized));
  }

  // Steam's sign-in service, answering as each test says.
  sealed class ScriptedSteam : ISteamSignIn
  {
    readonly List<ScriptedQr> qr = [];
    public List<ScriptedQr> Qr { get { lock (qr) return [.. qr]; } }
    public Exception? NextPassword;
    public bool NeedsGuardCode;
    public volatile bool WaitingForGuardCode;
    public string? GuardCode;

    public Task<IQrSignIn> BeginQrAsync(SteamClient client, AuthSessionDetails details)
    {
      lock (qr)
      {
        var session = new ScriptedQr($"qr-{qr.Count + 1}");
        qr.Add(session);
        return Task.FromResult<IQrSignIn>(session);
      }
    }

    public Task<IPendingSignIn> BeginCredentialsAsync(SteamClient client, AuthSessionDetails details)
    {
      var failure = Interlocked.Exchange(ref NextPassword, null);
      if (failure != null)
        return Task.FromException<IPendingSignIn>(failure);
      return Task.FromResult<IPendingSignIn>(new ScriptedPassword(this, details));
    }

    sealed class ScriptedPassword(ScriptedSteam steam, AuthSessionDetails details) : IPendingSignIn
    {
      public async Task<SignInResult> PollingWaitForResultAsync(CancellationToken token)
      {
        if (steam.NeedsGuardCode)
        {
          steam.WaitingForGuardCode = true;
          steam.GuardCode = await details.Authenticator!.GetDeviceCodeAsync(false).WaitAsync(token);
        }
        return new SignInResult(details.Username!, "refresh-token", null);
      }
    }
  }

  sealed class ScriptedQr(string code) : IQrSignIn
  {
    readonly TaskCompletionSource<SignInResult> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string ChallengeURL => code;
    public Action? ChallengeURLChanged { get; set; }
    public bool Cancelled { get; private set; }

    public void Approve(string account) => result.TrySetResult(new SignInResult(account, "refresh-token", null));
    public void Expire() => result.TrySetException(new AuthenticationException("Failed to poll status", EResult.Expired));

    public async Task<SignInResult> PollingWaitForResultAsync(CancellationToken token)
    {
      try
      {
        return await result.Task.WaitAsync(token);
      }
      catch (TaskCanceledException)
      {
        Cancelled = true;
        throw;
      }
    }
  }

  internal sealed class OfflineNetwork : global::INetworkManager
  {
    public ObjectPath ObjectPath => new("/test/network");
    public Task<T> GetAsync<T>(string propertyName) => Task.FromResult(default(T)!);
    public Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler, Action<Exception>? exception = null) =>
      Task.FromResult<IDisposable>(new Nothing());

    sealed class Nothing : IDisposable { public void Dispose() { } }
  }
}
