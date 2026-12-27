using System.Runtime.CompilerServices;
using NUnit.Framework.Interfaces;
using Steam.Config;
using Xdg.Directories;

[assembly: SteamBus.Tests.StaysInPrivateHome]

namespace SteamBus.Tests;

/// <summary>
/// The throwaway home of the whole test program: the code under test writes and deletes Steam's own files,
/// so no test may ever see the home of whoever runs it
/// </summary>
static class PrivateHome
{
  static string root = "";

  // Before any code of this program runs, a static field or a fixture's constructor included
  [ModuleInitializer]
  internal static void Enter()
  {
    root = Directory.CreateTempSubdirectory("steambus-tests-").FullName;
    var home = Directory.CreateDirectory(Path.Join(root, "home")).FullName;
    Environment.SetEnvironmentVariable("HOME", home);
    Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Join(home, ".local/share"));
    Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Join(home, ".config"));
    Environment.SetEnvironmentVariable("XDG_CACHE_HOME", Path.Join(home, ".cache"));
    Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Join(home, ".local/state"));

    // The old values are never put back: nothing after the tests may see the real home either
    AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(root, recursive: true);
    Check();
  }

  /// <summary>
  /// Throws when a path the code under test starts from lies outside the throwaway home
  /// </summary>
  internal static void Check()
  {
    Dictionary<string, string?> paths = new()
    {
      ["HOME"] = Environment.GetEnvironmentVariable("HOME"),
      ["the user's profile"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify),
      ["XDG_DATA_HOME"] = Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
      ["XDG_CONFIG_HOME"] = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
      ["XDG_CACHE_HOME"] = Environment.GetEnvironmentVariable("XDG_CACHE_HOME"),
      ["XDG_STATE_HOME"] = Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
      ["the data folder"] = BaseDirectory.DataHome,
      ["the config folder"] = BaseDirectory.ConfigHome,
      ["the cache folder"] = BaseDirectory.CacheHome,
      ["the state folder"] = BaseDirectory.StateHome,
      ["Steam's folder"] = SteamConfig.GetConfigDirectory(),
    };

    foreach (var (name, path) in paths)
      if (path == null || !Path.GetFullPath(path).StartsWith($"{root}/"))
        throw new InvalidOperationException($"A test must not reach a real home: {name} is '{path}', outside {root}");
  }
}

/// <summary>
/// Fails every test of the program, whatever its namespace, that starts or ends outside the throwaway home
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
sealed class StaysInPrivateHomeAttribute : Attribute, ITestAction
{
  public ActionTargets Targets => ActionTargets.Test;
  public void BeforeTest(ITest test) => PrivateHome.Check();
  public void AfterTest(ITest test) => PrivateHome.Check();
}
