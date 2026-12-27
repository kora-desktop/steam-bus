using Steam.Config;

// On purpose outside SteamBus.Tests: the guard has to hold in every namespace
namespace Elsewhere;

public class PrivateHomeTests
{
  // Read before NUnit runs any set up
  static readonly string ConfigAtStart = SteamConfig.GetConfigDirectory();

  [Test]
  public void EvenAStaticFieldSeesTheThrowawayHome() =>
    Assert.That(ConfigAtStart, Does.Contain("/steambus-tests-").And.EqualTo(SteamConfig.GetConfigDirectory()));

  [TestCase("HOME", "/home/somebody")]
  [TestCase("HOME", null)]
  [TestCase("XDG_DATA_HOME", "/home/somebody/.local/share")]
  [TestCase("XDG_CONFIG_HOME", "/home/somebody/.config")]
  [TestCase("XDG_CACHE_HOME", "/home/somebody/.cache")]
  [TestCase("XDG_STATE_HOME", null)]
  public void APathOutsideTheThrowawayHomeIsRefused(string variable, string? value)
  {
    var own = Environment.GetEnvironmentVariable(variable);
    try
    {
      Environment.SetEnvironmentVariable(variable, value);
      Assert.That(SteamBus.Tests.PrivateHome.Check, Throws.Exception);
    }
    finally
    {
      Environment.SetEnvironmentVariable(variable, own);
    }
  }
}
