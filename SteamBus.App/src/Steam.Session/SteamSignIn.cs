using SteamKit2;
using SteamKit2.Authentication;

namespace Steam.Session;

/// What a finished sign-in hands back.
public record SignInResult(string AccountName, string RefreshToken, string? NewGuardData);

/// A sign-in Steam is running, until it signs someone in or fails.
public interface IPendingSignIn
{
  Task<SignInResult> PollingWaitForResultAsync(CancellationToken token);
}

/// A QR sign-in: its code changes while it waits for a phone to approve it.
public interface IQrSignIn : IPendingSignIn
{
  string ChallengeURL { get; }
  Action? ChallengeURLChanged { get; set; }
}

/// Steam's sign-in requests, kept apart so tests can stand in for Steam.
public interface ISteamSignIn
{
  Task<IQrSignIn> BeginQrAsync(SteamClient client, AuthSessionDetails details);
  Task<IPendingSignIn> BeginCredentialsAsync(SteamClient client, AuthSessionDetails details);
}

sealed class SteamKitSignIn : ISteamSignIn
{
  public static readonly SteamKitSignIn Instance = new();

  public async Task<IQrSignIn> BeginQrAsync(SteamClient client, AuthSessionDetails details) =>
    new Qr(await client.Authentication.BeginAuthSessionViaQRAsync(details));

  public async Task<IPendingSignIn> BeginCredentialsAsync(SteamClient client, AuthSessionDetails details) =>
    new Credentials(await client.Authentication.BeginAuthSessionViaCredentialsAsync(details));

  static SignInResult Result(AuthPollResult result) => new(result.AccountName, result.RefreshToken, result.NewGuardData);

  sealed class Qr(QrAuthSession session) : IQrSignIn
  {
    public string ChallengeURL => session.ChallengeURL;

    public Action? ChallengeURLChanged
    {
      get => session.ChallengeURLChanged;
      set => session.ChallengeURLChanged = value;
    }

    public async Task<SignInResult> PollingWaitForResultAsync(CancellationToken token) =>
      Result(await session.PollingWaitForResultAsync(token));
  }

  sealed class Credentials(CredentialsAuthSession session) : IPendingSignIn
  {
    public async Task<SignInResult> PollingWaitForResultAsync(CancellationToken token) =>
      Result(await session.PollingWaitForResultAsync(token));
  }
}
