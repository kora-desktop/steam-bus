using System.Runtime.InteropServices;
using System.Text.Json;
using Tmds.DBus;
using SteamKit2;
using SteamKit2.Authentication;
using Playtron.Plugin;
using Steam.Content;
using Steam.Session;
using SteamBus.Auth;
using System.Security.Cryptography;
using System.Text;
using Xdg.Directories;
using Steam.Config;
using Steam.Cloud;
using System.Web;

namespace SteamBus.DBus;

using InstallOptionDescription = (string, string, string[]);

[Dictionary]
public class SteamClientProperties : IEnumerable<KeyValuePair<string, object>>
{
  public bool NetworkingEnabled;
  public bool WirelessEnabled;

  System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
  {
    return this.GetEnumerator();
  }

  public IEnumerator<KeyValuePair<string, object>> GetEnumerator()
  {
    yield return new KeyValuePair<string, object>(nameof(NetworkingEnabled), NetworkingEnabled);
    yield return new KeyValuePair<string, object>(nameof(WirelessEnabled), WirelessEnabled);
  }
}

[DBusInterface("inc.kora.SteamBus.SteamClient")]
public interface IDBusSteamClient : IDBusObject
{
  //Task<int> LoginAsync(string username, string password);
  Task<SteamClientProperties> GetAllAsync();

  Task<object> GetAsync(string prop);
  Task SetAsync(string prop, object val);
  //Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);

  // Signals functions must be prefixed with 'Watch'
  // Test signal
  Task<IDisposable> WatchPongAsync(Action<string> reply);
  Task<IDisposable> WatchConnectedAsync(Action<ObjectPath> reply);
  //Task<IDisposable> WatchLoggedInAsync(Action<string> reply);
  //Task<IDisposable> WatchLoggedOutAsync(Action<string> reply);
}

class DBusSteamClient : IDBusSteamClient, IPlaytronPlugin, IAuthPasswordFlow, IAuthCryptography, IUser, IAuthTwoFactorFlow, IAuthQrFlow, IPluginLibraryProvider, ICloudSaveProvider, IAuthenticator, IPluginDependencies
{
  // Path to the object on DBus (e.g. "/inc/kora/SteamBus/SteamClient0")
  public ObjectPath Path;
  // Depot Config Store used to retrieve installed apps informations
  private DepotConfigStore depotConfigStore;
  // Unique login ID used to allow multiple active login sessions from the same account
  private uint? loginId;
  // Two factor code task used to login to Steam
  private TaskCompletionSource<string>? tfaCodeTask;
  private bool needsDeviceConfirmation = false;
  // Steam session instance
  private SteamSession? session = null;
  // A client is showing a QR code. Steam runs one sign-in per session, so a password attempt replaces the
  // QR session, and one that fails or expires brings it back.
  private bool qrWanted = false;
  // Tests point sessions at a fake Steam.
  internal Func<SteamUser.LogOnDetails, string?, SteamSession>? NewSession;

  private string authFile = "auth.json";
  private string cacheDir = "cache";

  private PlaytronPluginProperties pluginInfo = new PlaytronPluginProperties();

  // Create an RSA keypair for secure secret sending
  private bool useEncryption = true;
  private RSA rsa = RSA.Create(2048);

  // Signal events
  public event Action<string>? OnPing;
  public event Action<ObjectPath>? OnClientConnected;
  public event Action<InstallStartedDescription>? OnInstallStarted;
  public event Action<InstallProgressedDescription>? OnInstallProgressed;
  public event Action<string>? OnInstallCompleted;
  public event Action<(string appId, string error)>? OnInstallFailed;
  public event Action<(string appId, string version)>? OnAppNewVersionFound;
  public event Action<(string appId, double progress)>? OnMoveItemProgressed;
  public event Action<(string appId, string installFolder)>? OnMoveItemCompleted;
  public event Action<(string appId, string error)>? OnMoveItemFailed;
  public event Action? InstalledAppsUpdated;
  public event Action<PropertyChanges>? OnUserPropsChanged;
  public event Action<string>? OnAuthError;
  public event Action<(bool previousCodeWasIncorrect, string message)>? OnTwoFactorRequired;
  public event Action<(string email, bool previousCodeWasIncorrect, string message)>? OnEmailTwoFactorRequired;
  public event Action<string>? OnConfirmationRequired;
  public event Action<string>? OnQrCodeUpdated;
  public event Action<ProviderItem[]>? OnLibraryUpdated;
  public event Action<CloudSyncProgress>? OnCloudSaveSyncProgressed;
  public event Action<CloudSyncFailure>? OnCloudSyncFailed;
  private readonly SaveBackup saveBackup = new(SaveBackup.DefaultRoot());
  private readonly LaunchRecords launchRecords = new();
  private readonly OwnGames ownGames = new();
  private static readonly TimeSpan EndedGameWait = TimeSpan.FromSeconds(10);

  private SteamClientApp steamClientApp;
  // Starts of the client one setup makes before it gives up on a client that keeps exiting mid-update
  private const int MAX_CLIENT_SETUP_STARTS = 3;
  private readonly object clientSetupLock = new();
  private Task? clientSetup;
  public event Action<InstallStartedDescription>? OnDependencyInstallStarted;
  public event Action<InstallProgressedDescription>? OnDependencyInstallProgressed;
  public event Action<string>? OnDependencyInstallCompleted;
  public event Action<(string appId, string error)>? OnDependencyInstallFailed;
  public event Action<(string appId, string version)>? OnDependencyAppNewVersionFound;
  public event Action<(string appId, uint step, uint steps)>? OnDependencyInstallStepChanged;
  public event Action<string>? OnLaunchReady;
  public event Action<(string appId, string error)>? OnLaunchError;


  private DepotConfigStore dependenciesStore;

  private bool isOnline = false;

  public static TaskCompletionSource? fetchingSteamClientData;
  public static bool steamClientLocked;

  private bool isSteamClientEnabled = true;

  // Creates a new DBusSteamClient instance with the given DBus path
  public DBusSteamClient(ObjectPath path, DepotConfigStore depotConfigStore, DepotConfigStore dependenciesStore, DisplayManager displayManager, INetworkManager networkManager)
  {
    steamClientApp = new SteamClientApp(displayManager, depotConfigStore, dependenciesStore);

    // DBus path to this Steam Client instance
    this.Path = path;

    // Depot configure store
    this.depotConfigStore = depotConfigStore;
    this.dependenciesStore = dependenciesStore;

    // Create a steam client config
    var config = SteamConfiguration.Create(builder =>
    {
      builder.WithConnectionTimeout(TimeSpan.FromSeconds(30));
      builder.WithDirectoryFetch(true);
    });

    // Create a unique random login ID for this client. This is required to
    // allow multiple active login sessions from the same public IP address.
    // https://github.com/SteamRE/SteamKit/pull/217
    Random random = new Random();
    this.loginId = (uint?)random.Next();

    // Security
    if (!this.useEncryption)
    {
      Console.WriteLine("WARNING: Encryption not being used for secure communication");
    }

    // Determine the file paths based on XDG environment
    this.authFile = $"{BaseDirectory.DataHome}/steambus/auth.json";

    // Ensure that the auth file exists
    if (!File.Exists(authFile))
    {
      Console.WriteLine("Auth file does not exist at '{0}'. Creating it.", authFile);
      Directory.CreateDirectory($"{BaseDirectory.DataHome}/steambus");
      var authSessions = new Dictionary<string, SteamAuthSession>();
      using StreamWriter writer = new StreamWriter(authFile, false);
      string? authSessionsSerialized = JsonSerializer.Serialize(authSessions);
      writer.Write(authSessionsSerialized);
    }

    // Ensure that the cache directory exists
    this.cacheDir = $"{BaseDirectory.CacheHome}/steambus";
    if (!Directory.Exists(cacheDir))
    {
      Console.WriteLine($"Cache directory does not exist at '{cacheDir}'. Creating it.");
      Directory.CreateDirectory(this.cacheDir);
    }

    networkManager.WatchPropertiesAsync((changes) =>
    {
      try
      {
        foreach (var (key, value) in changes.Changed)
        {
          if (key == "Connectivity" && value != null)
          {
            uint valueUint = (uint)value;
            NmConnectivityStatus connectivity = (NmConnectivityStatus)valueUint;
            var wasOnline = isOnline;
            isOnline = connectivity == NmConnectivityStatus.Full;

            if (wasOnline != isOnline)
            {
              Console.WriteLine($"Network online status changed: {isOnline}");

              if (isOnline)
                _ = Task.Run(OnOnline);
              else
                OnOffline();
            }
          }
        }
      }
      catch (Exception exception)
      {
        Console.Error.WriteLine($"Error occurred when listening to network manager property changes, err:{exception}");
      }
    });

    _ = Task.Run(async () =>
    {
      try
      {
        var connectivity = (NmConnectivityStatus)await networkManager.GetAsync<uint>("Connectivity");
        isOnline = connectivity == NmConnectivityStatus.Full;
        Console.WriteLine($"Initial network online status: {isOnline}");
      }
      catch (Exception exception)
      {
        Console.Error.WriteLine($"Error occurred when getting initial network online status, err:{exception}");
      }
    });
  }

  private async Task OnOnline()
  {
    if (this.session == null)
    {
      Console.WriteLine("SteamClient.OnOnline: session is null, skipping");
      return;
    }

    var wasPendingLogin = this.session.IsPendingLogin;
    Console.WriteLine($"SteamClient.OnOnline: wasPendingLogin={wasPendingLogin}, IsLoggedOn={this.session.IsLoggedOn}, IsConnected={this.session.SteamClient.IsConnected}");

    await this.session.OnOnline();

    Console.WriteLine($"SteamClient.OnOnline: After session.OnOnline() - wasPendingLogin={wasPendingLogin}, IsLoggedOn={this.session.IsLoggedOn}");
    if (!wasPendingLogin)
      await LaunchSteamClientToSyncTokens(session.GetLogonDetails());
  }

  private void OnOffline()
  {
    if (this.session == null)
    {
      Console.WriteLine("SteamClient.OnOffline: session is null, skipping");
      return;
    }
    if (this.session.IsPendingLogin)
    {
      Console.WriteLine($"SteamClient.OnOffline: IsPendingLogin=true, skipping. IsLoggedOn={this.session.IsLoggedOn}");
      return;
    }

    Console.WriteLine($"SteamClient.OnOffline: calling session.OnOffline(). IsLoggedOn={this.session.IsLoggedOn}, IsConnected={this.session.SteamClient.IsConnected}");
    this.session.OnOffline();
  }

  // Decrypt the given base64 encoded string using our private key
  private string Decrypt(string base64EncodedString)
  {
    byte[] base64EncodedBytes = Convert.FromBase64String(base64EncodedString);
    byte[] decrypted = this.rsa.Decrypt(base64EncodedBytes, RSAEncryptionPadding.OaepSHA256);
    return Encoding.UTF8.GetString(decrypted);
  }

  Task<PlaytronPluginProperties> IPlaytronPlugin.GetAllAsync()
  {
    return Task.FromResult(pluginInfo);
  }

  Task<object> IPlaytronPlugin.GetAsync(string prop)
  {
    switch (prop)
    {
      case "Id":
        return Task.FromResult((object)pluginInfo.Id);
      case "Version":
        return Task.FromResult((object)pluginInfo.Version);
      case "Name":
        return Task.FromResult((object)pluginInfo.Name);
      case "MinimumApiVersion":
        return Task.FromResult((object)pluginInfo.MinimumApiVersion);
      default:
        throw new NotSupportedException();
    }
  }

  // --- PluginDependencies Implementation

  // Gets a list of all installed dependencies
  Task<InstalledAppDescription[]> IPluginDependencies.GetInstalledDependenciesAsync()
  {
    return Task.FromResult(ClientSetup.Present(dependenciesStore.GetInstalledAppInfo(), SteamConfig.GetConfigDirectory()));
  }

  // Gets info about a single dependency item
  Task<ProviderItem> IPluginDependencies.GetDependencyItemAsync(string appIdString)
  {
    if (ParseAppId(appIdString) is not uint appId || appId != SteamClientApp.STEAM_CLIENT_APP_ID) throw DbusExceptionHelper.ThrowInvalidAppId();

    return Task.FromResult(new ProviderItem
    {
      id = SteamClientApp.STEAM_CLIENT_APP_ID.ToString(),
      app_type = (uint)AppType.Tool,
      name = "Steam",
      provider = "Steam",
      release_date = 0,
      release_state = ReleaseState.Released,
    });
  }

  // Gets a list of the dependencies required to run this plugin which need to be installed
  Task<ProviderItem[]> IPluginDependencies.GetRequiredDependenciesAsync()
  {
    return Task.FromResult<ProviderItem[]>([
      new ProviderItem
      {
        id = SteamClientApp.STEAM_CLIENT_APP_ID.ToString(),
        app_type = (uint)AppType.Tool,
        name = "Steam",
        provider = "Steam",
        release_date = 0,
        release_state = ReleaseState.Released,
      }
    ]);
  }

  // Starts installation of all the required dependencies
  Task IPluginDependencies.InstallAllRequiredDependenciesAsync()
  {
    lock (clientSetupLock)
    {
      var need = ClientSetup.Busy(clientSetup is { IsCompleted: false }, steamClientApp.updating, steamClientApp.running);
      if (need is ClientSetupNeed busy)
      {
        if (!SkipClientSetup(busy)) Console.WriteLine("Steam client setup is already under way");
        return Task.CompletedTask;
      }

      // Counts as a running setup while the client's version is asked for, so a second request waits for it
      clientSetup = Task.Run(() => CheckAndSetUpClient());

      // Not part of the setup, which has reported its end by then: a request that comes meanwhile would wait for another
      if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64) _ = InstallArmLibraryAfter(clientSetup);
    }

    return Task.CompletedTask;
  }

  // Saves the first launch after a client setup the wait for this download
  static async Task InstallArmLibraryAfter(Task setup)
  {
    try
    {
      await setup;
      var root = SteamConfig.GetConfigDirectory();
      if (ClientSetup.IsInstalled(root)) await ArmClientLibrary.UpdateForSetup(root, SteamClientApp.SteamLinksDirectory());
    }
    catch (Exception e)
    {
      Console.Error.WriteLine($"Could not install the Arm Steam client library after the client setup: {e}");
    }
  }

  // Reports a setup that has nothing to do as finished, false when another setup reports its own end
  bool SkipClientSetup(ClientSetupNeed need)
  {
    var reason = need switch
    {
      ClientSetupNeed.ClientRunning => "Steam client is running and keeps itself up to date",
      ClientSetupNeed.UpToDate => "Steam client is up to date",
      ClientSetupNeed.RecentlyChecked => "Steam client version could not be checked, and it was found up to date less than 6 hours ago",
      _ => null,
    };
    if (reason == null) return false;

    Console.WriteLine($"{reason}, not starting it");
    OnDependencyInstallCompleted?.Invoke(SteamClientApp.STEAM_CLIENT_APP_ID.ToString());
    return true;
  }

  // Compares the installed client with the latest one on Valve's update hosts, and only starts it when it is
  // missing or outdated. When no host answers, a check less than 6 hours old stands in.
  async Task CheckAndSetUpClient()
  {
    var stamp = ClientSetup.CheckedStampPath();
    var root = SteamConfig.GetConfigDirectory();
    var installed = ClientSetup.IsInstalled(root);
    var version = ClientVersionState.Unknown;
    try
    {
      if (installed) version = await ClientVersionCheck.CheckAsync(root);
    }
    catch (Exception e)
    {
      Console.Error.WriteLine($"Could not check the Steam client version: {e}");
    }

    ClientSetupNeed need;
    lock (clientSetupLock)
    {
      need = ClientSetup.Need(false, steamClientApp.updating, steamClientApp.running, installed, version, ClientSetup.LastChecked(stamp), DateTime.UtcNow);
      if (need == ClientSetupNeed.Run) steamClientApp.OnUpdateStarted();
    }

    if (need == ClientSetupNeed.UpToDate) ClientSetup.MarkChecked(stamp, DateTime.UtcNow);
    if (need != ClientSetupNeed.Run)
    {
      SkipClientSetup(need);
      return;
    }

    await SetUpClient(stamp, ClientSetup.ForceUpdateCheck(installed, version), ClientSetup.CheckProvesCurrent(installed, version));
  }

  // Starts the client until it has installed or updated itself. A client that exits once its update is
  // installed is started again to finish, a fresh install takes two downloads with a restart between them.
  async Task SetUpClient(string stamp, bool checkForUpdate, bool noUpdateProvesCurrent)
  {
    Console.WriteLine("Triggering steam client update");
    steamClientApp.DeferCompletionAfterExit = true;

    try
    {
      for (var start = 1; ; start++)
      {
        // Set once the update is in progress, an exit of the client from then on is reported by the client itself
        var awaitingUpdateEnd = false;

        try
        {
          try
          {
            await steamClientApp.Start(0, "", "", false, waitForUi: false, checkForUpdate: checkForUpdate);

            if (!steamClientApp.updating)
            {
              Console.WriteLine("No update is needed for steam client");

              // Wait for the client to exit before reporting, so a launch right after does not run into a client that is shutting down
              await steamClientApp.ShutdownSteamWithTimeoutAsync(SteamClientApp.STEAM_HEADLESS_SHUTDOWN_TIMEOUT);
              if (noUpdateProvesCurrent) ClientSetup.MarkChecked(stamp, DateTime.UtcNow);
              OnDependencyInstallCompleted?.Invoke(SteamClientApp.STEAM_CLIENT_APP_ID.ToString());
              return;
            }
          }
          catch (DBusException exception) when (exception.ErrorName == DbusErrors.DependencyUpdateRequired) { }

          awaitingUpdateEnd = true;
          if (steamClientApp.updateEndedTask != null) await steamClientApp.updateEndedTask.Task;

          if (steamClientApp.UpdateInstalledBeforeExit)
          {
            if (start < MAX_CLIENT_SETUP_STARTS)
            {
              Console.WriteLine("Steam client exited after installing its update, starting it again to finish");
              continue;
            }

            Console.Error.WriteLine($"Steam client exited during its update {start} times in a row, giving up");
            ClientSetup.ForgetCheck(stamp);
            OnDependencyInstallFailed?.Invoke((SteamClientApp.STEAM_CLIENT_APP_ID.ToString(), DbusErrors.DependencyError));
            return;
          }

          Console.WriteLine("Steam client update finished successfully");
          ClientSetup.MarkChecked(stamp, DateTime.UtcNow);
          return;
        }
        catch (Exception exception)
        {
          Console.Error.WriteLine($"Error occurred when performing steam client update, err:{exception}");
          ClientSetup.ForgetCheck(stamp);

          // A cancelled update was already reported as failed by the client, any other error was not
          if (!(awaitingUpdateEnd && exception is TaskCanceledException))
            OnDependencyInstallFailed?.Invoke((SteamClientApp.STEAM_CLIENT_APP_ID.ToString(), exception is DBusException dbusException ? dbusException.ErrorName : DbusErrors.DependencyError));
          return;
        }
        finally
        {
          steamClientApp.RunSteamShutdown();
        }
      }
    }
    finally
    {
      steamClientApp.DeferCompletionAfterExit = false;
    }
  }

  Task<IDisposable> IPluginDependencies.WatchInstallStartedAsync(Action<InstallStartedDescription> reply)
  {
    var res = SignalWatcher.AddAsync(this, nameof(OnDependencyInstallStarted), reply);
    steamClientApp.OnDependencyInstallStarted = OnDependencyInstallStarted;
    return res;
  }

  Task<IDisposable> IPluginDependencies.WatchInstallProgressedAsync(Action<InstallProgressedDescription> reply)
  {
    var res = SignalWatcher.AddAsync(this, nameof(OnDependencyInstallProgressed), reply);
    steamClientApp.OnDependencyInstallProgressed = OnDependencyInstallProgressed;
    return res;
  }

  Task<IDisposable> IPluginDependencies.WatchInstallCompletedAsync(Action<string> reply)
  {
    var res = SignalWatcher.AddAsync(this, nameof(OnDependencyInstallCompleted), reply);
    steamClientApp.OnDependencyInstallCompleted = OnDependencyInstallCompleted;
    return res;
  }

  Task<IDisposable> IPluginDependencies.WatchInstallFailedAsync(Action<(string appId, string error)> reply)
  {
    var res = SignalWatcher.AddAsync(this, nameof(OnDependencyInstallFailed), reply);
    steamClientApp.OnDependencyInstallFailed = OnDependencyInstallFailed;
    return res;
  }

  Task<IDisposable> IPluginDependencies.WatchDependencyNewVersionFoundAsync(Action<(string appId, string version)> reply)
  {
    var res = SignalWatcher.AddAsync(this, nameof(OnDependencyAppNewVersionFound), reply);
    steamClientApp.OnDependencyAppNewVersionFound = OnDependencyAppNewVersionFound;
    return res;
  }

  Task<IDisposable> IPluginDependencies.WatchInstallStepChangedAsync(Action<(string appId, uint step, uint steps)> reply)
  {
    var res = SignalWatcher.AddAsync(this, nameof(OnDependencyInstallStepChanged), reply);
    steamClientApp.OnDependencyInstallStepChanged = OnDependencyInstallStepChanged;
    return res;
  }

  // --- LibraryProvider Implementation

  Task<LibraryProviderProperties> IPluginLibraryProvider.GetAllAsync()
  {
    return Task.FromResult(new LibraryProviderProperties());
  }

  Task<object> IPluginLibraryProvider.GetAsync(string prop)
  {
    var props = new LibraryProviderProperties();
    switch (prop)
    {
      case "Name":
        return Task.FromResult((object)props.Name);
      case "Provider":
        return Task.FromResult((object)props.Provider);
      default:
        throw new NotSupportedException();
    }
  }

  // D-Bus calls wait this long for a login in progress; during an outage it never ends
  static readonly TimeSpan LoginWaitTimeout = TimeSpan.FromSeconds(20);

  async Task<bool> EnsureConnected()
  {
    // Ensure that a Steam session exists
    if (this.session is null)
    {
      Console.WriteLine("No active Steam session found");
      return false;
    }

    if (!await this.session!.WaitLoggingInTask(LoginWaitTimeout))
    {
      // Still logging in, not failed: a timeout, so the UI shows no sign-out for a blip
      Console.WriteLine("EnsureConnected: Timed out waiting for login to complete");
      throw DbusExceptionHelper.ThrowTimeout("Timed out waiting for Steam login to complete");
    }

    if (!this.session.IsLoggedOn)
    {
      Console.WriteLine("Not logged in to Steam");
      if (this.session.IsLoggedInElsewhere) throw DbusExceptionHelper.ThrowLoggedInElsewhere();
      return false;
    }
    if (this.session.SteamUser?.SteamID == null)
    {
      Console.WriteLine("Steam ID not found in steam connection");
      return false;
    }

    return true;
  }

  uint? ParseAppId(string appIdString)
  {
    // Convert the app id to a numerical id
    try
    {
      return uint.Parse(appIdString);
    }
    catch (Exception exception)
    {
      Console.WriteLine($"Invalid app id '{appIdString}': {exception}");
      return null;
    }
  }


  async Task<ProviderItem> IPluginLibraryProvider.GetProviderItemAsync(string appIdString)
  {
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();

    try
    {
      if ((session == null || !session.IsPendingLogin) && !await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
      await this.session!.WaitForLibrary();
      if (!this.session.ProviderItemMap.TryGetValue(appId, out var providerItem)) throw DbusExceptionHelper.ThrowInvalidAppId();
      return providerItem;
    }
    catch (Exception)
    {
      var providerItem = await SteamSession.GetProviderItemRequest(appId);
      if (providerItem != null) return (ProviderItem)providerItem;

      throw;
    }
  }

  async Task<ProviderItem[]> IPluginLibraryProvider.GetProviderItemsAsync()
  {
    if ((session == null || !session.IsPendingLogin) && !await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    await this.session!.WaitForLibrary();
    return [.. this.session.GetProviderItems()];
  }

  Task IPluginLibraryProvider.RefreshAsync()
  {
    Console.WriteLine("Refresh called, this is ignored...");
    return Task.FromResult(0);
  }

  async Task<string> IPluginLibraryProvider.GetItemMetadataAsync(string appIdString)
  {
    try
    {
      Console.WriteLine("GetItemMetadataAsync called for appIdString: {0}", appIdString);

      if (!await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
      if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();
      var CommonSection = session!.GetSteam3AppSection(appId, EAppInfoSection.Common);
      var name = CommonSection?["name"].Value?.ToString();
      Console.WriteLine("Getting item metadata for game: {0}", name);
      if (string.IsNullOrEmpty(name)) throw DbusExceptionHelper.ThrowInvalidAppId();

      var app_type = CommonSection?["type"].Value?.ToString() ?? "";
      if (app_type.Length > 1)
        app_type = char.ToUpper(app_type[0]) + app_type.ToLower()[1..];
      var parent_store_id = CommonSection?["parent"].Value?.ToString() ?? "";

      if (
        !string.Equals(app_type, "game", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(app_type, "demo", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(app_type, "beta", StringComparison.OrdinalIgnoreCase))
      {
        throw DbusExceptionHelper.ThrowInvalidAppId();
      }

      var options = new JsonSerializerOptions
      {
        PropertyNamingPolicy = JsonNamingPolicy.KebabCaseLower
      };

      var provider = new PlaytronProvider
      {
        provider = "steam",
        provider_app_id = appId.ToString(),
        parent_store_id = parent_store_id,
        store_id = appId.ToString(),
        product_store_link = $"https://store.steampowered.com/app/{appId}",
        known_dlc_store_ids = [],
        Namespace = "",
      };

      List<PlaytronImage> images = [];

      var heroImage = CommonSection?["library_assets_full"]?["library_hero"]?["image2x"]?["english"]?.Value?.ToString()
        ?? CommonSection?["library_assets_full"]?["library_hero"]?["image"]?["english"]?.Value?.ToString();
      if (heroImage != null)
      {
        images.Add(new PlaytronImage
        {
          url = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/{heroImage}",
          image_type = "hero",
          source = "steam",
          alt = "",
        });
      }

      string logoPositionStr = "";
      var pinnedPosition = CommonSection?["library_assets"]?["logo_position"]?["pinned_position"]?.Value?.ToString();
      if (pinnedPosition != null)
      {
        float.TryParse(
          CommonSection?["library_assets"]?["logo_position"]?["width_pct"]?.Value?.ToString(),
          out float widthPct
        );

        float.TryParse(
            CommonSection?["library_assets"]?["logo_position"]?["height_pct"]?.Value?.ToString(),
            out float heightPct
        );
        var position = new LogoPosition
        {
          pinned_position = pinnedPosition,
          width_pct = widthPct,
          height_pct = heightPct
        };
        logoPositionStr = JsonSerializer.Serialize(position);
      }

      var logoImage = CommonSection?["library_assets_full"]?["library_logo"]?["image2x"]?["english"]?.Value?.ToString()
       ?? CommonSection?["library_assets_full"]?["library_logo"]?["image"]?["english"]?.Value?.ToString();
      if (logoImage != null)
      {
        images.Add(new PlaytronImage
        {
          url = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/{logoImage}",
          image_type = "logo",
          source = "steam",
          alt = logoPositionStr,
        });
      }

      var library_image = CommonSection?["library_assets_full"]?["library_capsule"]?["image2x"]?["english"]?.Value?.ToString()
        ?? CommonSection?["library_assets_full"]?["library_capsule"]?["image"]?["english"]?.Value?.ToString();
      if (library_image != null)
      {
        images.Add(new PlaytronImage
        {
          url = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/{library_image}",
          image_type = "library",
          source = "steam",
          alt = "",
        });
      }

      var header_image = CommonSection?["header_image"]?["english"]?.Value?.ToString();
      if (header_image != null)
      {

        images.Add(new PlaytronImage
        {
          url = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/{header_image}",
          image_type = "header",
          source = "steam",
          alt = "",
        });
      }
      else
      {
        var logo_image = CommonSection?["logo"]?.Value?.ToString();
        if (logo_image != null)
        {
          images.Add(new PlaytronImage
          {
            url = $"https://cdn.fastly.steamstatic.com/steamcommunity/public/images/apps/{appId}/{logo_image}.jpg",
            image_type = "header",
            source = "steam",
            alt = "",
          });
        }
      }
      images.Add(new PlaytronImage
      {
        url = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/capsule_616x353.jpg",
        image_type = "capsule",
        source = "steam",
        alt = "",
      });

      var metadata = new ItemMetadata
      {
        Id = appId.ToString(),
        Name = name,
        Slug = appId.ToString(),
        Providers = [provider],
        Developers = [],
        Publishers = [],
        Tags = [],
        Description = "",
        Summary = "",
        Images = [.. images],
        app_type = app_type
      };


      return JsonSerializer.Serialize(metadata, options);
    }
    catch (DBusException exception)
    {
      Console.WriteLine($"GetItemMetadataAsync({appIdString}): {exception.ErrorName}");
      throw;
    }
    catch (Exception exception)
    {
      Console.WriteLine(exception.ToString());
      Console.WriteLine(exception.StackTrace);
      throw;
    }
  }

  async Task<LaunchOption[]> IPluginLibraryProvider.GetLaunchOptionsAsync(string appIdString, InstallOptions extraOptions)
  {
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();
    if ((session == null || !session.IsPendingLogin) && !await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    if (fetchingSteamClientData != null) await fetchingSteamClientData.Task;

    if (!session!.IsPendingLogin)
      await session!.RequestAppInfo(appId, false);

    var info = session!.GetSteam3AppSection(appId, EAppInfoSection.Config) ?? throw DbusExceptionHelper.ThrowInvalidAppId();
    var installedInfo = depotConfigStore.GetInstalledAppInfo(appId);
    List<LaunchOption> options = [];
    List<KeyValue> matchingOptions = [];
    List<KeyValue> defaultOptions = [];

    // Collect options that match our initial criteria
    foreach (var entry in info["launch"].Children)
    {
      bool isDefault = entry["type"]?.Value?.ToString() == "default";
      if (installedInfo is not null)
      {
        if (entry["config"]?["oslist"]?.Value != null && entry["config"]["oslist"].Value?.IndexOf(installedInfo.Value.Info.Os) == -1)
          continue;

        if (isDefault) defaultOptions.Add(entry);

        if (!AppDownloadOptions.IsForBranch(entry["config"]?["betakey"]?.Value, installedInfo.Value.Branch))
          continue;
      }
      // Put default options first
      if (isDefault)
        matchingOptions.Insert(0, entry);
      else
        matchingOptions.Add(entry);
    }

    if (matchingOptions.Count == 0)
    {
      matchingOptions = defaultOptions;
    }

    // Map entries into 
    foreach (var entry in matchingOptions)
    {
      List<string> HardwareTags = [];
      if (entry["config"]?["steamdeck"]?.Value == "1")
      {
        HardwareTags.Add("steamdeck");
      }

      LaunchOption option = new()
      {
        Description = entry["description"]?.Value ?? "",
        // TODO: consider using description_loc to use localized values of description.
        Executable = entry["executable"]?.Value ?? "",
        Arguments = entry["arguments"]?.Value ?? "",
        Environment = [
          ("SteamAppId", appIdString),
          ("STEAM_COMPAT_APP_ID", appIdString),
          ("SteamGameId", appIdString),
          ("SteamAppUser", session?.GetLogonDetails().Username ?? ""),
        ],
        WorkingDirectory = entry["workingdir"]?.Value ?? "",
        LaunchType = (uint)LaunchType.Unknown,
        HardwareTags = [.. HardwareTags]
      };
      // Perform normalization
      option.Executable = option.Executable.Replace('\\', System.IO.Path.DirectorySeparatorChar);
      option.WorkingDirectory = option.WorkingDirectory.Replace('\\', System.IO.Path.DirectorySeparatorChar);
      if (installedInfo != null)
      {
        if (!option.Executable.Contains("://"))
          option.Executable = System.IO.Path.GetFullPath(System.IO.Path.Join(installedInfo.Value.Info.InstalledPath, option.Executable));

        option.WorkingDirectory = System.IO.Path.GetFullPath(System.IO.Path.Join(installedInfo.Value.Info.InstalledPath, option.WorkingDirectory));
      }
      options.Add(option);
    }
    return [.. options];
  }

  async Task<InstallOptionDescription[]> IPluginLibraryProvider.GetInstallOptionsAsync(string appIdString)
  {
    if (!await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();

    var downloader = new ContentDownloader(session!, depotConfigStore);
    var options = await downloader.GetInstallOptions(appId);

    InstallOptionDescription[] res = [.. options.Select((option) => option.AsTuple())];

    return res;
  }

  private Dictionary<string, string> MapPostInstallRegistryValueToDict(PostInstallRegistryValue val)
  {
    var dict = new Dictionary<string, string>();
    if (val.Language != null) dict.Add("language", val.Language);
    dict.Add("group", val.Group);
    dict.Add("key", val.Key);
    dict.Add("value", val.Value);
    return dict;
  }

  private Dictionary<string, string> MapPostInstallRunProcessValueToDict(PostInstallRunProcess val)
  {
    var dict = new Dictionary<string, string>();
    if (val.HasRunKey != null) dict.Add("has_run_key", val.HasRunKey);
    if (val.Command != null) dict.Add("command", val.Command);
    if (val.MinimumHasRunValue != null) dict.Add("minimum_has_run_value", val.MinimumHasRunValue);
    if (val.RequirementOs.Is64BitWindows != null) dict.Add("is_64_bit_windows", val.RequirementOs.Is64BitWindows == true ? "true" : "false");
    if (val.RequirementOs.OsType != null) dict.Add("os_type", val.RequirementOs.OsType);
    dict.Add("name", val.Name);
    dict.Add("process", val.Process);
    dict.Add("no_clean_up", val.NoCleanUp ? "true" : "false");
    return dict;
  }

  async Task<string> IPluginLibraryProvider.GetPostInstallStepsAsync(string appIdString)
  {
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();

    var installDirectory = depotConfigStore.GetInstallDirectory(appId);

    if (installDirectory == null || !depotConfigStore.IsAppDownloaded(appId))
      throw DbusExceptionHelper.ThrowAppNotInstalled();

    var installScript = await InstallScript.CreateAsync(depotConfigStore, appId, installDirectory!);

    var options = new JsonSerializerOptions
    {
      PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    return JsonSerializer.Serialize(installScript.scripts, options);
  }

  async Task<InstalledAppDescription[]> IPluginLibraryProvider.GetInstalledAppsAsync()
  {
    if (this.session != null) await this.session.WaitForLibrary();
    return depotConfigStore.GetInstalledAppInfo();
  }

  async Task IPluginLibraryProvider.SyncInstalledAppsAsync()
  {
    var installedAppIds = depotConfigStore.GetInstalledAppInfo().Select((info) => info.AppId).ToHashSet();
    var importedAppIds = new List<string>();

    var libraryFoldersConfig = await LibraryFoldersConfig.CreateAsync();
    var directories = libraryFoldersConfig.GetInstallDirectories();
    var hadImport = false;

    foreach (var dir in directories)
    {
      var steamappsDir = Directory.GetParent(dir)?.FullName;
      if (steamappsDir == null || !Directory.Exists(steamappsDir)) continue;

      var files = Directory.EnumerateFiles(steamappsDir);

      foreach (var file in files)
      {
        if (!file.EndsWith(".acf") || file.EndsWith(".extra.acf"))
          continue;

        var appId = file.Split("_").LastOrDefault()?.Split(".").FirstOrDefault();
        if (appId == null || installedAppIds.Contains(appId))
          continue;

        if (await depotConfigStore.ImportApp(file))
        {
          installedAppIds.Add(appId);
          importedAppIds.Add(appId);
          hadImport = true;
        }
      }
    }

    if (hadImport)
    {
      var globalConfig = new GlobalConfig(GlobalConfig.DefaultPath());
      var userCompatConfig = session == null ? null : new UserCompatConfig(UserCompatConfig.DefaultPath(session.GetLogonDetails().AccountID));
      foreach (var appId in importedAppIds)
        depotConfigStore.VerifyAppsOsConfig(globalConfig, userCompatConfig, uint.Parse(appId));
      globalConfig.Save();
      userCompatConfig?.Save();

      InstalledAppsUpdated?.Invoke();
    }
  }

  async Task<int> IPluginLibraryProvider.InstallAsync(string appIdString, string disk, InstallOptions options)
  {
    Console.WriteLine($"Installing app: {appIdString}");
    // Wait until fully logged in if login pending (might be reconnecting)
    if (session != null && session.IsPendingLogin)
      // The wait takes the timeout itself, so its callback pump stops too
      await session.WaitForReconnect(LoginWaitTimeout);

    if (!await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();
    launchRecords.Forget(appId);
    if (fetchingSteamClientData != null) await fetchingSteamClientData.Task;

    // Create a content downloader for the given app
    var downloader = new ContentDownloader(session!, depotConfigStore);

    // Configure the download options
    var installdir = await downloader.GetAppInstallDir(appId);
    var installFolder = await Disk.GetInstallRootFromDevice(disk, installdir);
    var downloadOptions = new AppDownloadOptions(options, installFolder);

    // Start downloading the app
    try
    {
      // Run this in the background
      _ = Task.Run(() => downloader.DownloadAppAsync(appId, downloadOptions, OnInstallStarted, OnInstallProgressed, OnInstallCompleted, OnInstallFailed));
    }
    catch (Exception exception)
    {
      Console.WriteLine($"Failed to start app download for '{appId}': {exception.ToString()}");
      return 1;
    }

    return 0;
  }

  Task IPluginLibraryProvider.UninstallAsync(string appIdString)
  {
    Console.WriteLine($"Uninstalling app: {appIdString}");
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();
    depotConfigStore.RemoveInstalledApp(appId);
    launchRecords.Forget(appId);
    return Task.CompletedTask;
  }

  async Task IPluginLibraryProvider.MoveItemAsync(string appIdString, string disk)
  {
    Console.WriteLine($"Moving app: {appIdString}");

    uint appId;
    string newInstallDirectory;
    try
    {
      if (ParseAppId(appIdString) is not uint parsedAppId) throw DbusExceptionHelper.ThrowInvalidAppId();
      appId = parsedAppId;

      var installDir = depotConfigStore.GetInstallDirectory(appId);
      if (installDir == null) throw DbusExceptionHelper.ThrowAppNotInstalled();

      var installFolderName = new DirectoryInfo(installDir).Name;
      newInstallDirectory = await Disk.GetInstallRootFromDevice(disk, installFolderName);
    }
    catch (Exception exception)
    {
      // Also signal the failure, the caller may not wait for the reply
      var error = exception switch
      {
        DBusException dbusException => dbusException.ErrorName,
        UnauthorizedAccessException => DbusErrors.Permission,
        _ => DbusErrors.Generic,
      };
      Console.Error.WriteLine($"Failed to start move of app:{appIdString} to disk:{disk}, err:{exception}");
      OnMoveItemFailed?.Invoke((appIdString, error));
      if (exception is DBusException) throw;
      throw new DBusException(error, exception.Message);
    }

    _ = Task.Run(() => depotConfigStore.MoveInstalledApp(appId, newInstallDirectory, OnMoveItemProgressed, OnMoveItemCompleted, OnMoveItemFailed));
  }

  async Task IPluginLibraryProvider.CancelMoveItemAsync(string appIdString)
  {
    Console.WriteLine($"Cancelling move for app: {appIdString}");
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();

    await depotConfigStore.CancelMoveInstalledApp(appId);
  }

  async Task<EulaEntry[]> IPluginLibraryProvider.GetEulasAsync(string appIdString, string country, string locale)
  {
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();
    if ((session == null || !session.IsPendingLogin) && !await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();

    await this.session!.WaitForLibrary();
    await this.session!.RequestAppInfo(appId);

    var common = session!.GetSteam3AppSection(appId, EAppInfoSection.Common) ?? throw DbusExceptionHelper.ThrowInvalidAppId();
    var eulas = common["eulas"];
    if (eulas == KeyValue.Invalid)
      return [];

    var result = new List<EulaEntry>();

    foreach (var child in eulas.Children)
    {
      var allowedCountries = child["allowed_countries"];
      if (allowedCountries == KeyValue.Invalid)
        allowedCountries = child["countries"];

      if (country != string.Empty && allowedCountries != KeyValue.Invalid)
      {
        var countriesStr = allowedCountries.AsString();

        if (!string.IsNullOrEmpty(countriesStr))
        {
          var delimiter = countriesStr.Contains(",") == true ? "," : " ";
          var countries = countriesStr.Split(delimiter) ?? [];
          if (!countries.Contains(country))
            continue;
        }
      }

      var id = child["id"].AsString();
      var url = child["url"].AsString();
      if (id == null || url == null)
        continue;

      var uri = new Uri(url);
      var query = HttpUtility.ParseQueryString(uri.Query);
      query["eulaLang"] = Locale.LocaleToSteamCode(locale);
      var ub = new UriBuilder(uri);
      ub.Query = query.ToString();
      url = ub.Uri.ToString();

      result.Add(new EulaEntry
      {
        Id = id,
        Name = child["name"].AsString() ?? "",
        Version = child["version"].AsInteger(),
        Url = url,
        Body = "",
        Country = allowedCountries?.AsString() ?? "",
        Language = locale,
      });
    }

    return [.. result];
  }

  async Task IPluginLibraryProvider.PauseInstallAsync()
  {
    Console.WriteLine("Pausing current install");
    await ContentDownloader.PauseInstall();
  }

  async Task<string[]> IPluginLibraryProvider.PreLaunchHookAsync(string appIdString, bool wantsOfflineMode)
  {
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();

    // Wait until fully logged in if login pending (might be reconnecting)
    if (!wantsOfflineMode && session != null && session.IsPendingLogin)
      // The wait takes the timeout itself, so its callback pump stops too
      await session.WaitForReconnect(LoginWaitTimeout);

    if ((session == null || !session.IsPendingLogin) && !await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    if (steamClientApp.updating)
      return [SteamClientApp.STEAM_CLIENT_APP_ID.ToString()];

    var installedApp = depotConfigStore.GetInstalledAppOptions(appId);
    if (installedApp == null) throw DbusExceptionHelper.ThrowAppNotInstalled();

    if (fetchingSteamClientData != null) await fetchingSteamClientData.Task;

    if (!wantsOfflineMode && !isOnline)
      wantsOfflineMode = true;

    // Enforce apps being fully updated
    if (!wantsOfflineMode)
    {
      await session!.VerifyDownloadedApp(new ContentDownloader(session, depotConfigStore), installedApp);

      var installedAppInfo = depotConfigStore.GetInstalledAppInfo(appId);
      if (installedAppInfo?.Info.UpdatePending == true)
      {
        var version = session.GetSteam3AppBuildNumber(appId, installedAppInfo?.Branch ?? AppDownloadOptions.DEFAULT_BRANCH);
        OnAppNewVersionFound?.Invoke((appIdString, version.ToString()));
        throw DbusExceptionHelper.ThrowAppUpdateRequired();
      }
    }

    var launchRecord = wantsOfflineMode ? null : TakeLaunchRecord(appId);
    if (wantsOfflineMode) launchRecords.Forget(appId);

    session!.UpdateConfigFiles(wantsOfflineMode);

    try
    {
      if (!wantsOfflineMode && PlayedElsewhere(session) && ownGames.LastEnded is uint ended)
        await session.WaitForEndedGame(ended, EndedGameWait);
      if (!wantsOfflineMode && PlayedElsewhere(session)) throw DbusExceptionHelper.ThrowPlayingBlocked();
      ownGames.Started(appId);

      // Return early in case steam client is already running and ready
      if (steamClientLocked)
      {
        if (!steamClientApp.isLoggedIn && steamClientApp.readyTask != null) await steamClientApp.readyTask.Task;
        steamClientApp.forAppId = appIdString;
        OnLaunchReady?.Invoke(appIdString);
        RecordLaunch(appId, launchRecord);
        return [];
      }

      // A relaunch right after a quit keeps the client, or waits until the one shutting down has exited
      await steamClientApp.WaitForPreviousClient();
      // A client still logging in says it is ready itself, once Start has named the app
      if (steamClientApp.running && steamClientApp.isLoggedIn && !steamClientApp.updating)
      {
        steamClientApp.forAppId = appIdString;
        OnLaunchReady?.Invoke(appIdString);
        return [];
      }

      var logonDetails = session!.GetLogonDetails();
      if (!wantsOfflineMode && !steamClientApp.running) await BackUpSavesBeforeClientStart();
      await steamClientApp.Start(logonDetails.AccountID, appIdString, logonDetails.Username!, wantsOfflineMode);
    }
    catch (DBusException exception)
    {
      if (exception.ErrorName == DbusErrors.DependencyUpdateRequired)
        return [SteamClientApp.STEAM_CLIENT_APP_ID.ToString()];

      throw;
    }

    RecordLaunch(appId, launchRecord);
    return [];
  }

  bool PlayedElsewhere(SteamSession session) => session.playingBlocked && !ownGames.IsOurs(session.playingAppID);

  // Also called for a game that did not start
  Task IPluginLibraryProvider.PostLaunchHookAsync(string appId)
  {
    Console.WriteLine($"Running post launch hook for appId:{appId}");
    if (ownGames.Ended(ParseAppId(appId)))
    {
      Console.WriteLine("Keeping the steam client, another game plays on it");
      return Task.CompletedTask;
    }
    var shutdown = steamClientApp.RequestShutdown();
    _ = Task.Run(async () =>
    {
      try
      {
        var accountId = session?.SteamUser?.SteamID?.AccountID;
        if (accountId != null && ParseAppId(appId) is uint appIdVal)
        {
          // Wait for Steam to pick up game closing
          await Task.Delay(500, shutdown);
          // Check if the sync operation has been started
          await steamClientApp.WaitForSteamCloud((uint)accountId, appIdVal, TimeSpan.FromSeconds(15), shutdown);
        }
        // Send shutdown request
        await steamClientApp.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(8), shutdown);
      }
      catch (OperationCanceledException)
      {
        Console.WriteLine("A launch keeps the steam client running");
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Error on post launch hook process, ex:{ex}");
      }
    }
    );
    return Task.CompletedTask;
  }

  // InstallStart Signal
  Task<IDisposable> IPluginLibraryProvider.WatchInstallStartedAsync(Action<InstallStartedDescription> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnInstallStarted), reply);
  }

  // InstallProgressed Signal
  Task<IDisposable> IPluginLibraryProvider.WatchInstallProgressedAsync(Action<InstallProgressedDescription> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnInstallProgressed), reply);
  }

  Task<IDisposable> IPluginLibraryProvider.WatchLibraryUpdatedAsync(Action<ProviderItem[]> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnLibraryUpdated), reply);
  }

  // InstallCompleted Signal
  Task<IDisposable> IPluginLibraryProvider.WatchInstallCompletedAsync(Action<string> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnInstallCompleted), reply);
  }

  // InstallFailed Signal
  Task<IDisposable> IPluginLibraryProvider.WatchInstallFailedAsync(Action<(string appId, string error)> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnInstallFailed), reply);
  }

  // AppNewVersionFound Signal
  Task<IDisposable> IPluginLibraryProvider.WatchAppNewVersionFoundAsync(Action<(string appId, string version)> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnAppNewVersionFound), reply);
  }

  // MoveItemProgressed Signal
  Task<IDisposable> IPluginLibraryProvider.WatchMoveItemProgressedAsync(Action<(string appId, double progress)> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnMoveItemProgressed), reply);
  }

  // MoveItemCompleted Signal
  Task<IDisposable> IPluginLibraryProvider.WatchMoveItemCompletedAsync(Action<(string appId, string installFolder)> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnMoveItemCompleted), reply);
  }

  // MoveItemFailed Signal
  Task<IDisposable> IPluginLibraryProvider.WatchMoveItemFailedAsync(Action<(string appId, string error)> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnMoveItemFailed), reply);
  }

  // InstalledAppsUpdated Signal
  Task<IDisposable> IPluginLibraryProvider.WatchInstalledAppsUpdatedAsync(Action reply)
  {
    return SignalWatcher.AddAsync(this, nameof(InstalledAppsUpdated), reply);
  }

  // LaunchReady Signal
  Task<IDisposable> IPluginLibraryProvider.WatchLaunchReadyAsync(Action<string> reply)
  {
    var res = SignalWatcher.AddAsync(this, nameof(OnLaunchReady), reply);
    steamClientApp.OnLaunchReady = OnLaunchReady;
    return res;
  }

  // LaunchError Signal
  Task<IDisposable> IPluginLibraryProvider.WatchLaunchErrorAsync(Action<(string appId, string error)> reply)
  {
    var res = SignalWatcher.AddAsync(this, nameof(OnLaunchError), reply);
    steamClientApp.OnLaunchError = OnLaunchError;
    return res;
  }

  public void EmitInstalledAppsUpdated()
  {
    InstalledAppsUpdated?.Invoke();
  }

  SteamSession InitSession(SteamUser.LogOnDetails login, string? steamGuardData)
  {
    // Create a new Steam session using the given login details and the DBus interface
    // as an authenticator implementation.
    var session = NewSession?.Invoke(login, steamGuardData) ?? new SteamSession(login, depotConfigStore, steamGuardData, this);
    session.isOnline = isOnline;
    session.OnLibraryUpdated = OnLibraryUpdated;
    session.OnAppNewVersionFound = OnAppNewVersionFound;
    session.InstalledAppsUpdated = InstalledAppsUpdated;
    session.OnAuthError = OnAuthError;
    session.OnAuthUpdated = () => OnUserPropsChanged?.Invoke(new PropertyChanges([], ["Avatar", "Username", "Identifier", "Status"]));
    session.OnAvatarUpdated = () => OnUserPropsChanged?.Invoke(new PropertyChanges([], ["Avatar"]));

    // Subscribe to client callbacks
    session.SubscribeCallback<SteamClient.ConnectedCallback>(OnConnected);
    session.SubscribeCallback<SteamClient.DisconnectedCallback>(OnDisconnected);
    session.SubscribeCallback<SteamUser.LoggedOnCallback>(OnLoggedOn);
    session.SubscribeCallback<SteamUser.LoggedOffCallback>(OnLoggedOff);

    return session;
  }

  // Gets current status of the auth
  int GetCurrentAuthStatus()
  {
    var isLoggedOn = this.session?.IsLoggedOn ?? false;
    var IsPendingLogin = this.session?.IsPendingLogin ?? false;
    int status = isLoggedOn || IsPendingLogin ? (int)PluginProviderStatus.Authorized : (int)PluginProviderStatus.Unauthorized;
    if (this.needsDeviceConfirmation || (this.tfaCodeTask != null))
      status = (int)PluginProviderStatus.Requires2fa;
    else if (this.session?.IsReconnecting ?? false)
      status = (int)PluginProviderStatus.Reconnecting;
    return status;
  }

  // --- Password flow Implementation ---

  // Login using the given credentials. The password string should be encrypted
  // using the provided public key to prevent session bus eavesdropping.
  async Task IAuthPasswordFlow.LoginAsync(string username, string password)
  {
    // If an existing session exists, disconnect from it.
    // TODO: prevent logging in if already logged in?
    if (this.session != null)
    {
      Console.WriteLine("Disconnecting existing Steam session");
      this.session.Disconnect();
      needsDeviceConfirmation = false;
    }

    // The code on screen dies with the QR session; an empty one tells the client to stop showing it
    if (qrWanted)
      OnQrCodeUpdated?.Invoke("");

    Console.WriteLine($"Logging in for user: {username}");

    // Decrypt the password using our private key
    if (this.useEncryption && password != "")
    {
      password = this.Decrypt(password);
    }

    // Configure the user/pass for the session
    var login = new SteamUser.LogOnDetails();
    login.Username = username;
    login.Password = password != "" ? password : null;
    login.LoginID = this.loginId;
    string? steamGuardData = null;

    // Initiate the connection
    Console.WriteLine("Initializing Steam Client connection");
    this.session?.Dispose();
    var passwordSession = this.session = InitSession(login, steamGuardData);
    await passwordSession.Login();

    if (passwordSession.IsLoggedOn)
    {
      qrWanted = false;
      return;
    }

    // A wrong password, an expired Steam Guard code or a timeout: the QR code goes back on screen
    if (qrWanted && ReferenceEquals(this.session, passwordSession) && !passwordSession.IsPendingLogin)
    {
      Console.WriteLine("Password sign-in ended without signing in, starting a new QR session");
      StartQrSession();
    }
  }

  Task IAuthQrFlow.BeginAsync()
  {
    qrWanted = true;
    StartQrSession();
    return Task.FromResult(0);
  }

  void StartQrSession()
  {
    Console.WriteLine("Starting new auth session.");
    this.session?.Disconnect();
    var login = new SteamUser.LogOnDetails();
    string? steamGuardData = null;

    this.session?.Dispose();
    var qrSession = this.session = InitSession(login, steamGuardData);
    // A replaced session's late codes would put a dead QR code back on screen
    qrSession.OnNewQrCode = code =>
    {
      if (ReferenceEquals(this.session, qrSession))
        OnQrCodeUpdated?.Invoke(code);
    };
    qrSession.OnQrSignInExpired = () =>
    {
      if (!qrWanted || !ReferenceEquals(this.session, qrSession))
        return;
      Console.WriteLine("QR code expired, starting a new QR session");
      OnQrCodeUpdated?.Invoke("");
      // Runs on the expired session's callback thread, which disposing it waits for
      Task.Run(StartQrSession);
    };
    Console.WriteLine("Connecting to Steam...");
    Task.Run(qrSession.Login);
  }

  Task IAuthQrFlow.CancelAsync()
  {
    qrWanted = false;
    if (this.session is not null && this.session.GetLogonDetails().Username is null)
    {
      this.session.Disconnect();
    }
    return Task.FromResult(0);
  }


  Task<IDisposable> IAuthQrFlow.WatchCodeUpdatedAsync(System.Action<string> handler)
  {
    return SignalWatcher.AddAsync(this, nameof(OnQrCodeUpdated), handler);
  }

  async Task<bool> IUser.ChangeUserAsync(string user_id)
  {
    // If the same user is logged in just skip this.
    if (this.session != null)
    {
      var currentDetails = this.session.GetLogonDetails();
      if (this.session.IsLoggedOn && currentDetails.Username?.ToLower() == user_id.ToLower())
      {
        return true;
      }
    }

    steamClientApp.RunSteamShutdown();

    // Configure the user/pass for the session
    var login = new SteamUser.LogOnDetails();
    login.Username = user_id;
    login.LoginID = this.loginId;
    string? steamGuardData;
    try
    {
      Console.WriteLine("Checking {0} for exisiting auth session", authFile);
      string authFileJson = File.ReadAllText(authFile);
      Dictionary<string, SteamAuthSession>? authSessions = JsonSerializer.Deserialize<Dictionary<string, SteamAuthSession>>(authFileJson);

      // If a session exists for this user, set the previously stored guard data from it
      if (authSessions != null && authSessions!.ContainsKey(user_id.ToLower()))
      {
        Console.WriteLine("Found saved auth session for user: {0}", user_id);
        // Get the session data
        var authSession = authSessions![user_id.ToLower()];
        //this.accountName = authSession.accountName;
        //this.previouslyStoredGuardData = authSession.steamGuard;
        //this.refreshToken = authSession.refreshToken;
        //this.accessToken = authSession.accessToken;

        login.Password = null;
        login.AccessToken = authSession.refreshToken;
        login.ShouldRememberPassword = true;
        login.AccountID = authSession.accountId;
        steamGuardData = authSession.steamGuard;
      }
      else
      {
        return false;
      }
    }
    catch (Exception e)
    {
      Console.WriteLine("Failed to open auth.json for stored auth sessions: {0}", e);
      return false;
    }
    needsDeviceConfirmation = false;
    this.session?.Dispose();
    this.session = InitSession(login, steamGuardData);

    if (isOnline)
    {
      await this.session.Login();
      if (this.session.IsLoggedOn)
        OnUserPropsChanged?.Invoke(new PropertyChanges([], ["Avatar", "Username", "Identifier", "Status"]));

      return this.session.IsLoggedOn;
    }

    var isValid = login.AccessToken != null && !Jwt.IsExpired(login.AccessToken);

    if (isValid)
    {
      Console.WriteLine("No internet connection when changing user, skipping login");
      this.session.IsPendingLogin = true;
      OnUserPropsChanged?.Invoke(new PropertyChanges([], ["Avatar", "Username", "Identifier", "Status"]));
      return true;
    }

    Console.WriteLine("Session has expired, disconnecting");
    this.session?.Dispose();
    this.session = null;
    OnUserPropsChanged?.Invoke(new PropertyChanges([], ["Avatar", "Username", "Identifier", "Status"]));

    return false;
  }

  // Log out of the given account
  Task IUser.LogoutAsync(string userId)
  {
    if (session is not null && session.GetLogonDetails().Username == userId)
    {
      // Disconnect() logs off; Dispose() also stops the reconnect watchdog and callback pump.
      session.Disconnect();
      session.Dispose();
      session = null;
    }

    // This should invalidate all properties essentially making clients reload them
    OnUserPropsChanged?.Invoke(new PropertyChanges([], ["Avatar", "Username", "Identifier", "Status"]));

    steamClientApp.RunSteamShutdown();

    return Task.FromResult(0);
  }

  // Returns all properties of the DBusSteamClient
  Task<UserProperties> IUser.GetAllAsync()
  {
    var properties = new UserProperties();
    if (this.session != null)
    {
      var username = this.session.GetLogonDetails().Username;
      properties.Avatar = this.session.AvatarUrl;
      properties.Username = this.session.PersonaName;
      properties.Identifier = username is null ? "" : username;
      properties.Status = GetCurrentAuthStatus();
    }
    return Task.FromResult(properties);
  }

  // Return the value of the given property
  Task<object> IUser.GetAsync(string prop)
  {
    switch (prop)
    {
      case "Username":
        return Task.FromResult((object)(this.session?.PersonaName ?? ""));
      case "Avatar":
        return Task.FromResult((object)(this.session?.AvatarUrl ?? ""));
      case "Identifier":
        var username = this.session?.GetLogonDetails().Username;
        object user = username is null ? "" : username!;
        return Task.FromResult(user);
      case "Status":
        return Task.FromResult((object)GetCurrentAuthStatus());
      default:
        throw new NotImplementedException($"Invalid property: {prop}");
    }
  }

  // Set the value for the given property
  Task IUser.SetAsync(string prop, object val)
  {
    return Task.FromResult(0);
  }

  // Sets up sending signals when properties have changed
  Task<IDisposable> IUser.WatchPropertiesAsync(Action<PropertyChanges> handler)
  {
    return SignalWatcher.AddAsync(this, nameof(OnUserPropsChanged), handler);
  }

  // Sets up sending signals when auth errors have happened
  Task<IDisposable> IUser.WatchAuthErrorAsync(Action<string> handler)
  {
    return SignalWatcher.AddAsync(this, nameof(OnAuthError), handler);
  }


  // Invoked when connected to Steam
  void OnConnected(SteamClient.ConnectedCallback callback)
  {
    if (this.session == null)
    {
      return;
    }
    var logOnDetails = this.session.GetLogonDetails();
    Console.WriteLine("Connected to Steam! Logging in '{0}'...", logOnDetails.Username);

    // Emit DBus signal to inform interested applications
    OnClientConnected?.Invoke(Path);
  }


  // Invoked when the Steam client disconnects
  void OnDisconnected(SteamClient.DisconnectedCallback callback)
  {
    Console.WriteLine("Disconnected from Steam");

    // TODO: Send logout signal
  }


  // Invoked when the Steam client tries to log in
  void OnLoggedOn(SteamUser.LoggedOnCallback callback)
  {
    if (callback.Result != EResult.OK) return;

    if (this.session == null)
    {
      Console.WriteLine("Successfully logged in, but no session exists!");
      return;
    }

    Console.WriteLine("Successfully logged on!");
    var loginDetails = this.session!.GetLogonDetails()!;

    // Update the saved login sessions
    // Update the saved auth sessions with login details
    Dictionary<string, SteamAuthSession> authSessions;

    // Load or create the existing auth file to update available sessions
    try
    {
      Console.WriteLine("Loading auth sessions from path: {0}", authFile);
      string authFileJson = File.ReadAllText(authFile);
      authSessions = JsonSerializer.Deserialize<Dictionary<string, SteamAuthSession>>(authFileJson)!;
    }
    catch (Exception)
    {
      Console.WriteLine("No auth sessions exist. Creating new session.");
      authSessions = [];
    }

    // Create a new auth session for this login
    SteamAuthSession authSession = new SteamAuthSession();
    authSession.steamGuard = this.session.GetSteamGuardData();
    authSession.accountId = 0;
    authSession.accountName = loginDetails.Username;
    authSession.refreshToken = loginDetails.AccessToken;
    var steamUser = this.session.SteamUser;
    if (steamUser != null && steamUser!.SteamID != null)
    {
      authSession.accountId = steamUser!.SteamID!.AccountID;
    }
    Console.WriteLine($"Found steam id: {steamUser?.SteamID}");

    // Store the updated session for this user
    authSessions[authSession.accountName!.ToLower()] = authSession;

    // Update the auth file with the updated session details
    using StreamWriter writer = new StreamWriter(authFile, false);
    string? authSessionsSerialized = JsonSerializer.Serialize(authSessions);
    writer.Write(authSessionsSerialized);

    Console.WriteLine($"Updated saved logins at '{authFile}'");

    // TODO: We need to update all the appropriate VDF files to allow the Steam
    // client to use this session. The refresh token is stored in 'local.vdf'
    // encrypted using AES, with the key being the sha256 hash of the lowercased username.
    // The SymmetricDecrypt function can help with decrypting these values.
    var key = SHA256.HashData(Encoding.UTF8.GetBytes(authSession.accountName!.ToLower()));

    object user = authSession.accountName!;
    qrWanted = false;
    needsDeviceConfirmation = false;
    tfaCodeTask = null;
    OnUserPropsChanged?.Invoke(new PropertyChanges([new KeyValuePair<string, object>("Identifier", user), new KeyValuePair<string, object>("Status", 2)], ["Avatar", "Username"]));

    _ = Task.Run(async () =>
    {
      await Task.Delay(TimeSpan.FromSeconds(30));
      await LaunchSteamClientToSyncTokens(loginDetails);
    });
  }

  // The saves that hold the cloud's copy as the game starts, when a complete download came right before.
  LaunchRecord? TakeLaunchRecord(uint appId)
  {
    var account = session?.SteamUser?.SteamID?.AccountID;
    if (account == null) return null;
    var paths = launchRecords.DownloadedFor(account.Value, appId);
    if (paths == null)
    {
      Console.WriteLine("No complete save download before this launch of {0}, its upload deletes nothing", appId);
      return null;
    }
    try
    {
      var record = LaunchRecord.Take(Steam.Cloud.SteamCloud.MapFilePaths(paths), new RemoteCache(account.Value, appId).MapRemoteCacheFiles());
      Console.WriteLine("Launch record for {0}: {1} saves match the cloud", appId, record.Synced.Count);
      return record;
    }
    catch (Exception exception)
    {
      Console.Error.WriteLine($"No launch record for {appId}, its upload deletes nothing: {exception}");
      return null;
    }
  }

  void RecordLaunch(uint appId, LaunchRecord? record)
  {
    var account = session?.SteamUser?.SteamID?.AccountID;
    if (account == null) launchRecords.Forget(appId);
    else launchRecords.Launched(account.Value, appId, record);
  }

  // A signed-in client may sync any game's saves down from the cloud without asking, so copy what is on disk first
  async Task BackUpSavesBeforeClientStart()
  {
    var steamId = session?.SteamUser?.SteamID;
    if (session == null || steamId == null) return;

    InstalledAppDescription[] installedApps;
    try
    {
      installedApps = depotConfigStore.GetInstalledAppInfo();
    }
    catch (Exception exception)
    {
      Console.Error.WriteLine($"SAVE BACKUP FAILED before the Steam client start, unable to list installed games: {exception}");
      return;
    }

    foreach (var installed in installedApps)
    {
      if (!uint.TryParse(installed.AppId, out var appId)) continue;
      try
      {
        await session.RequestAppInfo(appId);
        if (!session.AppInfo.TryGetValue(appId, out var appInfo) || appInfo == null) continue;

        var paths = SavePaths.InProtonPrefix(SavePaths.Resolve(appId, appInfo, installed.Os, steamId, installed.InstalledPath), appId, installed.InstalledPath);
        var files = Steam.Cloud.SteamCloud.MapFilePaths(paths).Values.Select(file => new SaveFile(file.GetRemotePath(), file.FilePath));
        saveBackup.Backup(steamId.AccountID, appId, "client-start", files);
      }
      catch (Exception exception)
      {
        Console.Error.WriteLine($"SAVE BACKUP FAILED for app {appId} before the Steam client start, continuing without one: {exception}");
      }
    }
  }

  async Task LaunchSteamClientToSyncTokens(SteamUser.LogOnDetails loginDetails)
  {
    var isLoggedOn = session?.IsLoggedOn ?? false;
    if (!isLoggedOn || loginDetails.Username == null || steamClientApp.running || !isOnline || !isSteamClientEnabled) return;

    if (DateTime.UtcNow - steamClientApp.lastLoggedIn < TimeSpan.FromHours(6))
    {
      Console.WriteLine("Skipping steam client sync: Task ran less than 6 hours ago.");
      return;
    }

    fetchingSteamClientData = new();
    Console.WriteLine("Logging in with steam client to fetch latest data");

    try
    {
      await BackUpSavesBeforeClientStart();
      await steamClientApp.Start(loginDetails.AccountID, "", loginDetails.Username, false);
    }
    catch (Exception exception)
    {
      Console.Error.WriteLine($"Failed starting steam client to fetch data post login, err:{exception}");
    }
    finally
    {
      try
      {
        if (steamClientApp.updateEndedTask != null) await steamClientApp.updateEndedTask.Task;
      }
      catch (Exception) { }

      try
      {
        if (steamClientApp.readyTask != null) await steamClientApp.readyTask.Task;
      }
      catch (Exception) { }

      // Mark this process as finished
      fetchingSteamClientData?.TrySetResult();
      fetchingSteamClientData = null;

      // If game launch doesn't happen within 1 minute, close steam client
      steamClientLocked = true;
      await AsyncUtils.WaitForConditionAsync(() => !steamClientLocked || !steamClientApp.running, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));

      if (steamClientLocked)
      {
        try
        {
          steamClientLocked = false;
          Console.WriteLine("Shut down steam client after fetching data");

          // Only shut down steam client here if it hasn't been launched when launching an app
          if (string.IsNullOrEmpty(steamClientApp.forAppId))
            await steamClientApp.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception err)
        {
          Console.Error.WriteLine($"Error waiting and shutting down steam client after launching it to fetch configs: {err}");
        }
      }
    }

    fetchingSteamClientData?.TrySetResult();
    fetchingSteamClientData = null;
  }

  void OnLoggedOff(SteamUser.LoggedOffCallback callback)
  {
    Console.WriteLine("Logged off of Steam: {0}", callback.Result);
  }


  // Get the value of the given property
  public Task<object> GetAsync(string prop)
  {
    throw new NotImplementedException();
  }


  // Set the given property to the given value
  public Task SetAsync(string prop, object val)
  {
    throw new NotImplementedException();
  }


  // Returns all properties of the DBusSteamClient
  public Task<SteamClientProperties> GetAllAsync()
  {
    return Task.FromResult(new SteamClientProperties());
  }

  // Test signal
  public Task<IDisposable> WatchPongAsync(Action<string> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnPing), reply);
  }


  // Connected Signal; this method gets invoked once on initialization to create
  // the event action to be invoked when we want to fire a signal over DBus.
  public Task<IDisposable> WatchConnectedAsync(Action<ObjectPath> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnClientConnected), reply);
  }

  async Task<string> WaitForTfaCode()
  {
    if (tfaCodeTask != null)
      tfaCodeTask.TrySetCanceled();
    tfaCodeTask = new();

    var timeoutTask = Task.Delay(60000);
    var completedTask = await Task.WhenAny(tfaCodeTask.Task, timeoutTask);

    if (completedTask == timeoutTask)
    {
      tfaCodeTask.TrySetCanceled();
      throw new TimeoutException("Waiting for 2fa code timed out");
    }

    return await tfaCodeTask.Task;
  }


  // --- IAuthenticator implementation ---

  /// <summary>
  /// This method is called when the account being logged into requires 2-factor authentication using the authenticator app.
  /// </summary>
  /// <param name="previousCodeWasIncorrect">True when previously provided code was incorrect.</param>
  /// <returns>The 2-factor auth code used to login. This is the code that can be received from the authenticator app.</returns>
  async Task<string> IAuthenticator.GetDeviceCodeAsync(bool previousCodeWasIncorrect)
  {
    // Emit a signal that a 2-factor code is required using the authenticator app
    OnTwoFactorRequired?.Invoke((previousCodeWasIncorrect, "Enter the two-factor code from the Steam authenticator app."));

    // Wait for a UI to call SendTwoFactor() with the code
    Console.WriteLine("Waiting for application to send two-factor code");
    string code = await WaitForTfaCode();
    Console.WriteLine("Sending the two-factor code to Steam");

    // Return the code from this function to continue login flow
    return code;
  }


  /// <summary>
  /// This method is called when the account being logged into uses Steam Guard email authentication. This code is sent to the user's email.
  /// </summary>
  /// <param name="email">The email address that the Steam Guard email was sent to.</param>
  /// <param name="previousCodeWasIncorrect">True when previously provided code was incorrect.</param>
  /// <returns>The Steam Guard auth code used to login.</returns>
  async Task<string> IAuthenticator.GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
  {
    // Emit a signal that a 2-factor code is required using Steam Guard email authentication
    OnEmailTwoFactorRequired?.Invoke((email, previousCodeWasIncorrect, $"Enter the two-factor code sent to {email}"));

    // Wait for a UI to call SendTwoFactor() with the code
    Console.WriteLine("Waiting for application to send two-factor code");
    string code = await WaitForTfaCode();
    Console.WriteLine("Sending the two-factor code to Steam");

    // Return the code from this function to continue login flow
    return code;
  }


  /// <summary>
  /// This method is called when the account being logged has the Steam Mobile App and accepts authentication notification prompts.
  ///
  /// Return false if you want to fallback to entering a code instead.
  /// </summary>
  /// <returns>Return true to poll until the authentication is accepted, return false to fallback to entering a code.</returns>
  Task<bool> IAuthenticator.AcceptDeviceConfirmationAsync()
  {
    // TODO: Have this be configurable
    Console.WriteLine("Waiting for mobile confirmation...");
    needsDeviceConfirmation = true;
    OnConfirmationRequired?.Invoke("Confirm sign in on the Steam Mobile App");
    return Task.FromResult(true);
  }

  // --- Two-factor Implementation ---

  Task IAuthTwoFactorFlow.SendCodeAsync(string code)
  {
    if (string.IsNullOrEmpty(code))
    {
      Console.WriteLine("No 2fa code provided");
      OnAuthError?.Invoke(DbusErrors.AuthenticationError);
      return Task.CompletedTask;
    }

    if (tfaCodeTask != null)
    {
      Console.WriteLine($"Got 2FA code ({code.Length} chars)");
      tfaCodeTask.TrySetResult(code);
      tfaCodeTask = null;
    }
    else
    {
      Console.WriteLine("No login session in progress");
      OnAuthError?.Invoke(DbusErrors.AuthenticationError);
    }

    return Task.CompletedTask;
  }


  Task<IDisposable> IAuthTwoFactorFlow.WatchTwoFactorRequiredAsync(Action<(bool previousCodeWasIncorrect, string message)> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnTwoFactorRequired), reply);
  }


  Task<IDisposable> IAuthTwoFactorFlow.WatchEmailTwoFactorRequiredAsync(Action<(string email, bool previousCodeWasIncorrect, string message)> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnEmailTwoFactorRequired), reply);
  }

  Task<IDisposable> IAuthTwoFactorFlow.WatchConfirmationRequiredAsync(System.Action<string> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnConfirmationRequired), reply);
  }

  // Return the public key to the client to send encrypted messages
  Task<(string keyType, string data)> IAuthCryptography.GetPublicKeyAsync()
  {
    string pubKey = this.rsa.ExportRSAPublicKeyPem();
    return Task.FromResult(("RSA-SHA256", pubKey));
  }

  public ObjectPath ObjectPath { get { return Path; } }

  // -- Cloud saves Implementation --

  async Task<CloudPathObject[]> IPluginLibraryProvider.GetSavePathPatternsAsync(string appIdString, string platform)
  {
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();
    if (!await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    await session!.RequestAppInfo(appId, false);
    // A cached public_only answer has no ufs section: ask Steam again before deciding.
    if (!session.AppInfo.TryGetValue(appId, out var appInfo) || appInfo == null || !SteamSession.HasFullInfo(appId, appInfo))
    {
      await session.RequestAppInfo(appId, true);
      session.AppInfo.TryGetValue(appId, out appInfo);
    }

    Console.WriteLine("Getting paths for {0}", appId);
    var installedInfo = depotConfigStore.GetInstalledAppInfo(appId);
    var results = SavePaths.ResolveKnown(appId, appInfo, platform, this.session!.SteamUser!.SteamID!, installedInfo?.Info.InstalledPath);
    if (results.Length == 0) Console.WriteLine("Steam Cloud is not configured for this game.");
    return results;
  }

  Task<IDisposable> ICloudSaveProvider.WatchCloudSaveSyncProgressedAsync(Action<CloudSyncProgress> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnCloudSaveSyncProgressed), reply);
  }

  Task<IDisposable> ICloudSaveProvider.WatchCloudSaveSyncFailedAsync(Action<CloudSyncFailure> reply)
  {
    return SignalWatcher.AddAsync(this, nameof(OnCloudSyncFailed), reply);
  }

  async Task ICloudSaveProvider.CloudSaveDownloadAsync(string appIdString, string platform, bool force, CloudPathObject[] paths)
  {
    try
    {
      await CloudSaveDownloadAsync(appIdString, platform, force, paths);
    }
    catch (TaskCanceledException)
    {
      Console.WriteLine("Task cancelled during cloud save download, trying again");
      await CloudSaveDownloadAsync(appIdString, platform, force, paths);
    }
  }

  async Task CloudSaveDownloadAsync(string appIdString, string platform, bool force, CloudPathObject[] paths)
  {
    if (ParseAppId(appIdString) is not uint appidParsed) throw DbusExceptionHelper.ThrowInvalidAppId();
    launchRecords.DownloadStarted(appidParsed);
    if (!await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    if (!isOnline) throw DbusExceptionHelper.ThrowNotOnline();
    if (this.session?.steamCloud == null)
    {
      Console.WriteLine("Steam Cloud not initialized");
      throw CloudSyncCompletion.Failure(appIdString, failure => OnCloudSyncFailed?.Invoke(failure), SyncState.Download);
    }
    var platformToSync = GetRemoteStoragePlatform(platform);
    Console.WriteLine("CloudDownload for {0}", appidParsed);
    var remoteCacheFile = new RemoteCache(this.session.SteamUser!.SteamID!.AccountID, appidParsed);
    var changeNumber = remoteCacheFile.GetChangeNumber();
    Console.WriteLine("Cached change number {0}", changeNumber);
    // Request changelist
    var changelist = await this.session.steamCloud.GetFilesChangelistAsync(appidParsed, changeNumber);
    if (changelist == null)
    {
      Console.WriteLine("Failed to get changelist");
      throw CloudSyncCompletion.Failure(appIdString, failure => OnCloudSyncFailed?.Invoke(failure), SyncState.Download);
    }
    Console.WriteLine("Current change: {0}", changelist.current_change_number);

    // Check if there are any changes we need to apply
    var cachedFiles = remoteCacheFile.MapRemoteCacheFiles();
    var localFiles = Steam.Cloud.SteamCloud.MapFilePaths(paths);
    var analysis = CloudUtils.AnalyzeSaves(changelist, cachedFiles, localFiles, platformToSync);

    if (changelist.current_change_number == changeNumber && analysis.missingLocal.Count == 0)
    {
      Console.WriteLine("files are synced");
      await CloudSyncCompletion.CompleteDownloadAsync(appIdString, null, () => { },
        progress => OnCloudSaveSyncProgressed?.Invoke(progress), failure => OnCloudSyncFailed?.Invoke(failure));
      launchRecords.DownloadCompleted(this.session.SteamUser.SteamID.AccountID, appidParsed, paths);
      return;
    }

    if (!force && changeNumber != null && changelist.current_change_number != changeNumber && analysis.changedSinceSync)
    {
      var local = analysis.conflictDetails.local;
      var remote = analysis.conflictDetails.remote;
      OnCloudSyncFailed?.Invoke(new CloudSyncFailure
      {
        AppdId = appIdString,
        Error = DbusErrors.CloudConflict,
        Local = local,
        Remote = remote,
        SyncState = (uint)SyncState.Download,
      });
      throw DbusExceptionHelper.ThrowCloudConflict();
    }

    // Collect files that need to be downloaded/restored
    List<RemoteCacheFile> filesToDownload = [];
    // Files to restore
    foreach (var file in analysis.missingLocal)
    {
      file.SyncState = ERemoteStorageSyncState.inprogress;
      filesToDownload.Add(file);
    }
    // potentially new fiels from the cloud
    foreach (var file in changelist.files)
    {
      if ((file.platforms_to_sync & (uint)platformToSync) == 0) continue;
      var path = "";
      if (changelist.path_prefixes.Count > 0 && file.ShouldSerializepath_prefix_index())
      {
        path = changelist.path_prefixes[(int)file.path_prefix_index];
      }
      var cloudpath = $"{path}{file.file_name}";
      cachedFiles.TryGetValue(cloudpath.ToLower(), out var remoteCacheEntry);
      var currentFile = new RemoteCacheFile(file, cloudpath);
      // compare existing cached entry if we have the same hash
      if (remoteCacheEntry is not null && remoteCacheEntry.Sha1() == currentFile.Sha1()) continue;
      remoteCacheEntry ??= currentFile;
      remoteCacheEntry.RemoteTime = file.time_stamp;
      remoteCacheEntry.PersistState = file.persist_state;
      remoteCacheEntry.SyncState = ERemoteStorageSyncState.inprogress;
      filesToDownload.Add(remoteCacheEntry);
    }

    List<Task<(RemoteCacheFile, Exception?)>> downloadTasks = [];
    var httpClient = new HttpClient();
    SemaphoreSlim semaphore = new(4);
    uint totalSize = 0;
    uint downloaded = 0;
    var targets = CloudUtils.PrepareDownload(this.session.SteamUser.SteamID.AccountID, appidParsed, filesToDownload, paths, saveBackup);
    foreach (var (downloadFile, fspath) in targets)
    {
      totalSize += downloadFile.Size;
      downloadTasks.Add(CloudUtils.DownloadFileAsync(appidParsed, downloadFile, fspath, semaphore, httpClient, this.session.steamCloud));
    }
    string? currentError = null;
    while (downloadTasks.Count != 0)
    {
      var completedTask = await Task.WhenAny(downloadTasks);
      downloadTasks.Remove(completedTask);
      (var file, var exception) = completedTask.Result;
      if (exception is null)
      {
        downloaded += file.Size;
        OnCloudSaveSyncProgressed?.Invoke(new CloudSyncProgress
        {
          AppdId = appIdString,
          Progress = CloudSyncCompletion.TransferProgress(downloaded, totalSize),
          SyncState = (uint)SyncState.Download,
        });
      }
      else
      {
        Console.WriteLine("a file encountered an error {0}", exception);
        currentError = CloudSyncCompletion.FileError(exception, currentError, SyncState.Download);
      }
    }

    await RecordCloudStateAsync(appidParsed, remoteCacheFile, paths, platformToSync, [], SyncState.Download);
    await CloudSyncCompletion.CompleteDownloadAsync(appIdString, currentError,
      () => WriteAutocloud(paths),
      progress => OnCloudSaveSyncProgressed?.Invoke(progress),
      failure => OnCloudSyncFailed?.Invoke(failure));
    launchRecords.DownloadCompleted(this.session.SteamUser.SteamID.AccountID, appidParsed, paths);
    Console.WriteLine("Download complete");
  }

  async Task ICloudSaveProvider.CloudSaveUploadAsync(string appid, string platform, bool force, CloudPathObject[] paths)
  {
    try
    {
      await CloudSaveUploadAsync(appid, platform, force, paths);
    }
    catch (TaskCanceledException)
    {
      Console.WriteLine("Task cancelled during cloud save upload, trying again");
      await CloudSaveUploadAsync(appid, platform, force, paths);
    }
  }

  async Task CloudSaveUploadAsync(string appid, string platform, bool force, CloudPathObject[] paths)
  {
    if (ParseAppId(appid) is not uint appidParsed) throw DbusExceptionHelper.ThrowInvalidAppId();
    if (!await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    if (!isOnline) throw DbusExceptionHelper.ThrowNotOnline();
    while (!string.IsNullOrEmpty(steamClientApp.forAppId) && steamClientApp.running)
    {
      await Task.Delay(500);
    }

    if (this.session?.steamCloud == null)
    {
      Console.WriteLine("Steam Cloud not initialized");
      throw CloudSyncCompletion.Failure(appid, failure => OnCloudSyncFailed?.Invoke(failure));
    }

    var platformToSync = GetRemoteStoragePlatform(platform);

    var localFiles = Steam.Cloud.SteamCloud.MapFilePaths(paths);
    Console.WriteLine("CloudUpload for {0}", appidParsed);
    var remoteCacheFile = new RemoteCache(this.session.SteamUser!.SteamID!.AccountID, appidParsed);
    var changeNumber = remoteCacheFile.GetChangeNumber();
    var changelist = await this.session.steamCloud.GetFilesChangelistAsync(appidParsed, changeNumber);
    if (changelist == null)
    {
      throw CloudSyncCompletion.Failure(appid, failure => OnCloudSyncFailed?.Invoke(failure));
    }
    var cachedFiles = remoteCacheFile.MapRemoteCacheFiles();
    var analysis = CloudUtils.AnalyzeSaves(changelist, cachedFiles, localFiles, platformToSync);
    Console.WriteLine("Current change number {0}", changelist.current_change_number);
    Console.WriteLine("Local change number {0}", changeNumber);
    if (changelist.ShouldSerializecurrent_change_number() && changelist.current_change_number != changeNumber && changelist.files.Count > 0)
    {
      if (!force)
      {
        Console.WriteLine("Potential conflict, different change numbers detected");
        var local = analysis.conflictDetails.local;
        var remote = analysis.conflictDetails.remote;
        OnCloudSyncFailed?.Invoke(new CloudSyncFailure
        {
          AppdId = appid,
          Error = DbusErrors.CloudConflict,
          Local = local,
          Remote = remote,
          SyncState = (uint)SyncState.Upload,
        });
        throw DbusExceptionHelper.ThrowCloudConflict();
      }
      Console.WriteLine("Focefully uploading files");
    }
    Console.WriteLine("Before upload analysis: Changed locally: {0} Missing local: {1}", analysis.changedLocal.Count, analysis.missingLocal.Count);
    var launchRecord = launchRecords.TakeForUpload(this.session.SteamUser.SteamID.AccountID, appidParsed);
    var cloudChanged = changelist.ShouldSerializecurrent_change_number() && changelist.current_change_number != changeNumber;
    var (deletes, refused) = LaunchRecord.Deletes(launchRecord, localFiles, cachedFiles, cloudChanged);
    if (deletes.Count > 0)
      Console.WriteLine("Deleting {0} cloud files the game removed during the session", deletes.Count);
    if (refused != null && analysis.missingLocal.Count > 0)
      Console.WriteLine("Keeping {0} cloud files that are not on this device: {1}", analysis.missingLocal.Count, refused);
    else if (analysis.missingLocal.Count > deletes.Count)
      Console.WriteLine("Keeping {0} cloud files that were not on this device at launch", analysis.missingLocal.Count - deletes.Count);
    if (analysis.changedLocal.Count == 0 && deletes.Count == 0)
    {
      Console.WriteLine("Nothing to do");
      await CloudSyncCompletion.CompleteUploadAsync(appid, null, () => Task.FromResult(true), () => { },
        progress => OnCloudSaveSyncProgressed?.Invoke(progress), failure => OnCloudSyncFailed?.Invoke(failure));
      return;
    }
    // Begin upload
    var (filesToUpload, filesToDelete) = CloudUtils.PlanUpload(analysis, deletes);
    if (filesToUpload.Count == 0)
    {
      await CloudSyncCompletion.CompleteUploadAsync(appid, null,
        () => DeleteRemovedSavesAsync(appidParsed, true, filesToDelete, remoteCacheFile, paths, platformToSync),
        () => WriteAutocloud(paths),
        progress => OnCloudSaveSyncProgressed?.Invoke(progress),
        failure => OnCloudSyncFailed?.Invoke(failure));
      Console.WriteLine("Upload complete");
      return;
    }

    var uploadData = await this.session.steamCloud.BeginAppUploadBatch(appidParsed, [.. filesToUpload], []);
    if (uploadData == null)
    {
      Console.WriteLine("Failed to initialize upload with steam services");
      throw CloudSyncCompletion.Failure(appid, failure => OnCloudSyncFailed?.Invoke(failure));
    }

    Console.WriteLine("New change number is {0}", uploadData.app_change_number);
    Console.WriteLine("Uploading files to batch {0}", uploadData.batch_id);

    SemaphoreSlim semaphore = new(4);
    uint totalSize = 0;
    uint uploaded = 0;
    var httpClient = new HttpClient();
    List<Task<(RemoteCacheFile, Exception?)>> uploadTasks = [];

    foreach (var file in analysis.changedLocal)
    {
      // Described by the file on disk: a cached entry holds the sha and size of the copy before it.
      var uploadFile = new RemoteCacheFile(file);
      totalSize += uploadFile.Size;
      var fspath = uploadFile.GetRemotePath();
      // Map the path to file system
      foreach (var location in paths)
      {
        // If there is no variable, we want a default location
        if (location.alias.Length == 0)
        {
          if (fspath[0] != '%')
          {
            fspath = System.IO.Path.Join(location.path, fspath);
          }
          continue;
        }
        var newpath = fspath.Replace(location.alias, location.path, StringComparison.CurrentCultureIgnoreCase);
        if (newpath != fspath)
        {
          fspath = newpath;
          break;
        }
      }
      var task = CloudUtils.UploadFileAsync(appidParsed, uploadFile, fspath, uploadData.batch_id, semaphore, httpClient, this.session.steamCloud);
      uploadTasks.Add(task);
    }
    string? currentError = null;
    while (uploadTasks.Count != 0)
    {
      var completedTask = await Task.WhenAny(uploadTasks);
      uploadTasks.Remove(completedTask);
      (var file, var exception) = completedTask.Result;
      if (exception is null)
      {
        uploaded += file.Size;

        OnCloudSaveSyncProgressed?.Invoke(new CloudSyncProgress
        {
          AppdId = appid,
          Progress = CloudSyncCompletion.TransferProgress(uploaded, totalSize),
          SyncState = (uint)SyncState.Upload,
        });
      }
      else
      {
        Console.WriteLine("a file encountered an error {0}", exception);
        currentError = CloudSyncCompletion.FileError(exception, currentError, SyncState.Upload);
      }
    }
    var eResult = currentError == null ? EResult.OK : EResult.Fail;
    await CloudSyncCompletion.CompleteUploadAsync(appid, currentError,
      async () =>
      {
        bool committed;
        try
        {
          committed = await this.session.steamCloud.CompleteAppUploadBatch(appidParsed, uploadData.batch_id, (uint)eResult) != null;
        }
        finally
        {
          // Steam advances the change number even for a failed batch, so the cache is read back either way.
          await RecordCloudStateAsync(appidParsed, remoteCacheFile, paths, platformToSync, [], SyncState.Upload);
        }
        var uploadsCommitted = committed && currentError == null;
        return await DeleteRemovedSavesAsync(appidParsed, uploadsCommitted, filesToDelete, remoteCacheFile, paths, platformToSync) && committed;
      },
      () => WriteAutocloud(paths),
      progress => OnCloudSaveSyncProgressed?.Invoke(progress),
      failure => OnCloudSyncFailed?.Invoke(failure));
    Console.WriteLine("Upload complete");
  }

  async Task<bool> DeleteRemovedSavesAsync(uint appId, bool uploadsCommitted, IReadOnlyList<string> deletes, RemoteCache cache, CloudPathObject[] paths, ERemoteStoragePlatform platform)
  {
    try
    {
      return await CloudUtils.DeleteAfterUploadsAsync(this.session!.steamCloud!, appId, uploadsCommitted, deletes);
    }
    finally
    {
      if (uploadsCommitted && deletes.Count > 0)
        await RecordCloudStateAsync(appId, cache, paths, platform, deletes, SyncState.Upload);
    }
  }

  // Records what Steam Cloud now holds as the cache Steam's client syncs from.
  Task RecordCloudStateAsync(uint appId, RemoteCache cache, CloudPathObject[] paths, ERemoteStoragePlatform platform, IReadOnlyCollection<string> deleted, SyncState direction)
  {
    var steamCloud = this.session!.steamCloud!;
    return CloudCacheState.RecordAsync(cache, () => steamCloud.GetFilesChangelistAsync(appId, null),
      () => Steam.Cloud.SteamCloud.MapFilePaths(paths), platform, deleted, direction);
  }

  void WriteAutocloud(CloudPathObject[] paths)
  {
    KeyValue autocloud = new("steam_autocloud.vdf");
    autocloud.Children.Add(new KeyValue("accountid", this.session!.SteamUser!.SteamID!.AccountID.ToString()));
    foreach (var location in paths)
    {
      if (location.alias.Length == 0) continue;
      var path = System.IO.Path.Join(location.path, "steam_autocloud.vdf");
      Disk.EnsureParentFolderExists(path);
      autocloud.SaveToFileWithAtomicRename(path);
    }
  }

  public async Task<ulong> GetDownloadSizeAsync(string appIdString, InstallOptions options)
  {
    if (!await EnsureConnected()) throw DbusExceptionHelper.ThrowNotLoggedIn();
    if (ParseAppId(appIdString) is not uint appId) throw DbusExceptionHelper.ThrowInvalidAppId();
    if (fetchingSteamClientData != null) await fetchingSteamClientData.Task;

    // Create a content downloader for the given app
    var downloader = new ContentDownloader(session!, depotConfigStore);

    // Configure the download options
    var downloadOptions = new AppDownloadOptions(options, "");

    return await downloader.GetTotalDownloadSizeAsync(appId, downloadOptions);
  }

  private ERemoteStoragePlatform GetRemoteStoragePlatform(string platform)
  {
    ERemoteStoragePlatform platformToSync = ERemoteStoragePlatform.Windows; // Decide what platform we sync
    switch (platform)
    {
      case "linux":
        platformToSync = ERemoteStoragePlatform.Linux;
        break;
      case "windows":
        platformToSync = ERemoteStoragePlatform.Windows;
        break;
      case "macos":
        platformToSync = ERemoteStoragePlatform.OSX;
        break;
    }
    return platformToSync;
  }

  public void SetSteamClientEnabled(bool isSteamClientEnabled)
  {
    if (this.isSteamClientEnabled == isSteamClientEnabled) return;

    Console.WriteLine($"Setting steam client enabled: {isSteamClientEnabled}");

    this.isSteamClientEnabled = isSteamClientEnabled;

    if (!isSteamClientEnabled)
      steamClientApp.RunSteamShutdown();
    else if (session != null)
      _ = Task.Run(async () => await LaunchSteamClientToSyncTokens(session.GetLogonDetails()));
  }
}
