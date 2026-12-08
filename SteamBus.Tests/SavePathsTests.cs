using Playtron.Plugin;
using SteamKit2;
using Steam.Cloud;

namespace SteamBus.Tests;

public class SavePathsTests
{
  const uint App = 2321470;
  static readonly SteamID Account = new(1234, EUniverse.Public, EAccountType.Individual);

  static KeyValue AppInfo(string savePath, string rootOverrides) => KeyValue.LoadFromString($$"""
    "appinfo"
    {
      "ufs"
      {
        "maxnumfiles" "100"
        "savefiles"
        {
          "0"
          {
            "root" "WinAppDataLocalLow"
            "path" "{{savePath}}"
            "pattern" "*.dat"
          }
        }
        "rootoverrides"
        {
          {{rootOverrides}}
        }
      }
    }
    """)!;

  static string OverrideWith(string transforms, string addPath = "") => $$"""
    "0"
    {
      "root" "WinAppDataLocalLow"
      "os" "linux"
      "oscompare" "="
      "useinstead" "LinuxXdgDataHome"
      {{(addPath == "" ? "" : $"\"addpath\" \"{addPath}\"")}}
      "pathtransforms"
      {
        {{transforms}}
      }
    }
    """;

  static CloudPathObject Save(KeyValue appInfo) =>
    SavePaths.Resolve(App, appInfo, "linux", Account, null).Single(location => location.alias != "");

  static string Data(string rest) => Path.Join(Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? Path.Join(Environment.GetEnvironmentVariable("HOME") ?? "~", ".local/share"), rest);

  [Test]
  public void ARootOverrideWithoutTransformsMapsToTheNewRoot()
  {
    var location = Save(AppInfo("Studio/Game", OverrideWith("")));
    Assert.That(location.path, Is.EqualTo(Data("Studio/Game")));
    Assert.That(location.alias, Is.EqualTo("%WinAppDataLocalLow%Studio/Game"));
  }

  [Test]
  public void APathTransformChangesTheFolderTheSavesAreReadFrom()
  {
    var transform = "\"0\" { \"find\" \"Studio/Game\" \"replace\" \"studio/game-saves\" }";
    var location = Save(AppInfo("Studio/Game", OverrideWith(transform)));
    Assert.That(location.path, Is.EqualTo(Data("studio/game-saves")));
    // The cloud file name still comes from the original root and path.
    Assert.That(location.alias, Is.EqualTo("%WinAppDataLocalLow%Studio/Game"));
  }

  [Test]
  public void APathTransformMatchesWithoutRegardToCase()
  {
    var transform = "\"0\" { \"find\" \"STUDIO\" \"replace\" \"Other\" }";
    Assert.That(Save(AppInfo("Studio/Game", OverrideWith(transform))).path, Is.EqualTo(Data("Other/Game")));
  }

  [Test]
  public void PathTransformsApplyInOrderAfterAddPath()
  {
    var transforms = "\"0\" { \"find\" \"Game\" \"replace\" \"Saves\" } \"1\" { \"find\" \"Saves\" \"replace\" \"Final\" } \"2\" { \"find\" \"extra\" \"replace\" \"base\" }";
    var location = Save(AppInfo("Studio/Game", OverrideWith(transforms, addPath: "extra/")));
    Assert.That(location.path, Is.EqualTo(Data("base/Studio/Final")));
  }

  [Test]
  public void ABackslashInATransformMatchesTheSlashesOfThePath()
  {
    var transform = "\"0\" { \"find\" \"Studio\\\\Game\" \"replace\" \"Studio\\\\Saves\" }";
    Assert.That(Save(AppInfo("Studio\\\\Game", OverrideWith(transform))).path, Is.EqualTo(Data("Studio/Saves")));
  }

  [Test]
  public void AnEmptyFindLeavesThePathAlone()
  {
    var transform = "\"0\" { \"find\" \"\" \"replace\" \"x\" }";
    Assert.That(Save(AppInfo("Studio/Game", OverrideWith(transform))).path, Is.EqualTo(Data("Studio/Game")));
  }

  // What Steam gives an account that may not see the app in full: no name, no ufs section.
  static KeyValue PublicOnly() => KeyValue.LoadFromString($$"""
    "appinfo"
    {
      "appid" "{{App}}"
      "public_only" "1"
    }
    """)!;

  static KeyValue Full(string ufs) => KeyValue.LoadFromString($$"""
    "appinfo"
    {
      "appid" "{{App}}"
      "common" { "name" "A game" "type" "Game" }
      {{ufs}}
    }
    """)!;

  static Tmds.DBus.DBusException? ResolveError(KeyValue? appInfo)
  {
    try
    {
      SavePaths.ResolveKnown(App, appInfo, "linux", Account, null);
      return null;
    }
    catch (Tmds.DBus.DBusException e)
    {
      return e;
    }
  }

  [Test]
  public void AppInfoThatDidNotLoadIsAnErrorNotAGameWithoutCloud()
  {
    Assert.That(ResolveError(null)?.ErrorName, Is.EqualTo(DbusErrors.ContentNotFound));
  }

  [Test]
  public void PublicOnlyAppInfoIsAnErrorNotAGameWithoutCloud()
  {
    Assert.That(ResolveError(PublicOnly())?.ErrorName, Is.EqualTo(DbusErrors.ContentNotFound));
  }

  [Test]
  public void AGameSteamSaysHasNoCloudHasNoSavePaths()
  {
    Assert.That(SavePaths.ResolveKnown(App, Full(""), "linux", Account, null), Is.Empty);
    Assert.That(SavePaths.ResolveKnown(App, Full("\"ufs\" { \"maxnumfiles\" \"0\" }"), "linux", Account, null), Is.Empty);
  }

  [Test]
  public void AGameWithCloudHasItsSavePaths()
  {
    Assert.That(SavePaths.ResolveKnown(App, Full("\"ufs\" { \"maxnumfiles\" \"100\" }"), "linux", Account, null), Is.Not.Empty);
  }
}
