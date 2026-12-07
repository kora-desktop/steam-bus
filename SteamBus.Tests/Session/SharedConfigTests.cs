using Steam.Config;
using SteamKit2;

namespace SteamBus.Tests.Session;

// sharedconfig.vdf roams to the user's other devices through Steam Cloud, so a sign-in here never touches it.
// In this namespace for PrivateHome: the files live under the throwaway HOME.
public class SharedConfigTests
{
  const string Sub = "76561190000000000";

  string accountId = "";
  string userData = "";
  string sharedConfigPath = "";
  LoginUsersConfig loginUsers = null!;

  [SetUp]
  public void SetUp()
  {
    accountId = Guid.NewGuid().ToString("N");
    userData = Path.Join(SteamConfig.GetConfigDirectory(), "userdata", accountId);
    sharedConfigPath = Path.Join(userData, "7", "remote", "sharedconfig.vdf");

    var loginUsersPath = Path.Join(SteamConfig.GetConfigDirectory(), "config", $"loginusers-{accountId}.vdf");
    Directory.CreateDirectory(Path.GetDirectoryName(loginUsersPath)!);
    loginUsers = new LoginUsersConfig(loginUsersPath);
    loginUsers.SetUser(Sub, "account", "Persona");
  }

  [Test]
  public void SignInCreatesNoRoamingConfig()
  {
    loginUsers.UpdateConfigFiles(Sub, accountId, wantsOfflineMode: false);

    Assert.That(Directory.Exists(Path.Join(userData, "7")), Is.False);
  }

  [Test]
  public void SignInLeavesTheRoamingConfigAsItIs()
  {
    const string content = "\"UserRoamingConfigStore\"\n{\n\t\"DisableAllToasts\"\t\t\"0\"\n\t\"Language\"\t\t\"german\"\n}\n";
    Directory.CreateDirectory(Path.GetDirectoryName(sharedConfigPath)!);
    File.WriteAllText(sharedConfigPath, content);

    loginUsers.UpdateConfigFiles(Sub, accountId, wantsOfflineMode: false);

    Assert.That(File.ReadAllText(sharedConfigPath), Is.EqualTo(content));
  }

  [Test]
  public void SignInStillSilencesThisDevicesFriendNotifications()
  {
    loginUsers.UpdateConfigFiles(Sub, accountId, wantsOfflineMode: false);

    var local = KeyValue.LoadAsText(Path.Join(userData, "config", "localconfig.vdf"))!;
    Assert.That(local["friends"]["Notifications_ShowMessage"].AsString(), Is.EqualTo("0"));
    Assert.That(local["friends"]["Sounds_PlayMessage"].AsString(), Is.EqualTo("0"));
  }
}
