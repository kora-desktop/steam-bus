using Steam.Content;

namespace SteamBus.Tests;

public class LaunchBranchTests
{
  // QUIET Demo (4231950) has one launch option for "default" and one for "develop"
  [TestCase(null, "public", true)]
  [TestCase(null, "develop", true)]
  [TestCase("default", "public", true)]
  [TestCase("default", "develop", false)]
  [TestCase("develop", "public", false)]
  [TestCase("develop", "develop", true)]
  [TestCase("public", "public", true)]
  public void ALaunchOptionIsOnlyForTheBranchOfItsBetaKey(string? betaKey, string branch, bool expected)
  {
    Assert.That(AppDownloadOptions.IsForBranch(betaKey, branch), Is.EqualTo(expected));
  }
}
