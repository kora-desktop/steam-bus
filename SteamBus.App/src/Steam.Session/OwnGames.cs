namespace Steam.Session;

// The games started on our own Steam client. It can play several at once, and Steam reports each of them
// to this session as playing elsewhere.
public class OwnGames
{
  readonly object gate = new();
  readonly HashSet<uint> playing = [];
  uint? lastEnded;

  // Steam still counts it as playing for a moment
  public uint? LastEnded { get { lock (gate) return lastEnded; } }

  public void Started(uint app)
  {
    lock (gate) playing.Add(app);
  }

  // Whether another one still plays
  public bool Ended(uint? app)
  {
    lock (gate)
    {
      if (app is uint id) playing.Remove(id);
      lastEnded = app;
      return playing.Count > 0;
    }
  }

  // Whether `app`, which Steam reports, plays on our client. While that plays another game, so does the one
  // that just ended.
  public bool IsOurs(uint app)
  {
    lock (gate) return playing.Contains(app) || (playing.Count > 0 && app == lastEnded);
  }
}
