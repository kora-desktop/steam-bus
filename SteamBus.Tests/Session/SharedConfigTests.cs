using Steam.Config;
using SteamKit2;

namespace SteamBus.Tests.Session;

// In this namespace for PrivateHome: the files live under the throwaway HOME.
public class SharedConfigTests
{
  const string AccountMarker = "LoginUsersOnlyAccountName";

  string accountId = "";
  string sharedConfigPath = "";
  LoginUsersConfig loginUsers = null!;

  [SetUp]
  public void SetUp()
  {
    accountId = Guid.NewGuid().ToString("N");
    sharedConfigPath = Path.Join(SteamConfig.GetConfigDirectory(), "userdata", accountId, "7", "remote", "sharedconfig.vdf");

    var loginUsersPath = Path.Join(SteamConfig.GetConfigDirectory(), "config", $"loginusers-{accountId}.vdf");
    Directory.CreateDirectory(Path.GetDirectoryName(loginUsersPath)!);
    loginUsers = new LoginUsersConfig(loginUsersPath);
    loginUsers.SetUser("76561190000000000", AccountMarker, "Persona");
    loginUsers.Save();
  }

  KeyValue Write(string content)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(sharedConfigPath)!);
    File.WriteAllText(sharedConfigPath, content);
    return KeyValue.LoadFromString(content)!;
  }

  [Test]
  public void MissingFileIsCreatedWithTheToastSettings()
  {
    loginUsers.UpdateUserSharedConfig(accountId);

    var saved = KeyValue.LoadAsText(sharedConfigPath)!;
    Assert.That(saved.Name, Is.EqualTo("UserRoamingConfigStore"));
    Assert.That(saved["DisableAllToasts"].AsString(), Is.EqualTo("1"));
    Assert.That(saved["DisableToastsInGame"].AsString(), Is.EqualTo("1"));
  }

  [Test]
  public void ExistingSettingsAreKept()
  {
    Write("""
      "UserRoamingConfigStore"
      {
        "Software"
        {
          "Valve"
          {
            "Steam"
            {
              "Language"    "french"
              "Apps"
              {
                "440"
                {
                  "Tags"    "favorite"
                }
              }
            }
          }
        }
        "DisableAllToasts"    "0"
        "SomethingElse"       "keep me"
      }
      """);

    loginUsers.UpdateUserSharedConfig(accountId);

    var saved = KeyValue.LoadAsText(sharedConfigPath)!;
    Assert.That(saved.Name, Is.EqualTo("UserRoamingConfigStore"));
    Assert.That(saved["Software"]["Valve"]["Steam"]["Language"].AsString(), Is.EqualTo("french"));
    Assert.That(saved["Software"]["Valve"]["Steam"]["Apps"]["440"]["Tags"].AsString(), Is.EqualTo("favorite"));
    Assert.That(saved["SomethingElse"].AsString(), Is.EqualTo("keep me"));
    Assert.That(saved["DisableAllToasts"].AsString(), Is.EqualTo("1"));
    Assert.That(saved["DisableToastsInGame"].AsString(), Is.EqualTo("1"));
  }

  [Test]
  public void LoginUsersContentNeverLandsInSharedConfig()
  {
    Write("\"UserRoamingConfigStore\"\n{\n\t\"Language\"\t\"german\"\n}\n");

    loginUsers.UpdateUserSharedConfig(accountId);

    var text = File.ReadAllText(sharedConfigPath);
    Assert.That(text, Does.Not.Contain(AccountMarker));
    Assert.That(text, Does.Not.Contain("\"users\""));
    Assert.That(text, Does.Not.Contain("RememberPassword"));
  }

  [Test]
  public void UnreadableFileIsLeftAlone()
  {
    const string broken = "\"UserRoamingConfigStore\"\n{\n\t\"Language\"\t\"german";
    Write(broken);

    Assert.DoesNotThrow(() => loginUsers.UpdateUserSharedConfig(accountId));

    Assert.That(File.ReadAllText(sharedConfigPath), Is.EqualTo(broken));
  }

  [Test]
  public void FileOfAnotherKindIsLeftAlone()
  {
    var other = "\"users\"\n{\n\t\"1\"\n\t{\n\t\t\"AccountName\"\t\"someone\"\n\t}\n}\n";
    Write(other);

    loginUsers.UpdateUserSharedConfig(accountId);

    Assert.That(File.ReadAllText(sharedConfigPath), Is.EqualTo(other));
  }
}
