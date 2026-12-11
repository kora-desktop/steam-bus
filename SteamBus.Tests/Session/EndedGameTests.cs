using System.Diagnostics;
using static SteamBus.Tests.Session.SessionHarness;

namespace SteamBus.Tests.Session;

// A game quit here keeps Steam reporting playing as blocked for about a second; a launch in that time
// waits for it instead of failing with PlayingBlocked.
[NonParallelizable]
public class EndedGameTests
{
  const uint Quit = 281200;

  static async Task<SessionHarness> Playing(uint appId)
  {
    var h = await Create();
    await h.LogOn();
    h.Post(PlayingState(appId, blocked: true));
    await WaitUntil(() => h.Session.playingBlocked, "Steam reports the game playing");
    return h;
  }

  [Test, Timeout(30_000)]
  public async Task ALaunchRightAfterAQuitWaitsForSteamToSeeTheGameEnd()
  {
    await using var h = await Playing(Quit);

    var clock = Stopwatch.StartNew();
    var wait = h.Session.WaitForEndedGame(Quit, TimeSpan.FromSeconds(10));
    await Task.Delay(300);
    Assert.That(wait.IsCompleted, Is.False);
    h.Post(PlayingState(0, blocked: false));

    Assert.That(await wait.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
    Assert.That(h.Session.playingBlocked, Is.False);
    Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)));
  }

  [Test, Timeout(30_000)]
  public async Task AGamePlayedElsewhereStillBlocksAtOnce()
  {
    await using var h = await Playing(1339620);

    var clock = Stopwatch.StartNew();
    Assert.That(await h.Session.WaitForEndedGame(Quit, TimeSpan.FromSeconds(10)), Is.False);
    Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)));
  }

  [Test, Timeout(30_000)]
  public async Task AGameSteamNeverSeesEndStopsBlockingTheWaitInTime()
  {
    await using var h = await Playing(Quit);

    Assert.That(await h.Session.WaitForEndedGame(Quit, TimeSpan.FromMilliseconds(300)), Is.False);
    Assert.That(h.Session.playingBlocked, Is.True);
  }

  [Test, Timeout(30_000)]
  public async Task NothingBlockedNeedsNoWait()
  {
    await using var h = await Create();
    await h.LogOn();

    Assert.That(h.Session.WaitForEndedGame(Quit, TimeSpan.FromSeconds(10)).IsCompletedSuccessfully, Is.True);
  }
}
