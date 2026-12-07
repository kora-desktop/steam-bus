# Steam Bus

DBus interface for interacting with Steam API

## Usage

Login

```bash
busctl --user call inc.kora.SteamBus \
  /inc/kora/SteamBus/SteamClient0 \
  inc.kora.auth.PasswordFlow \
  Login "ss" "myuser" 'mypassword'
```

2FA

```bash
busctl --user call inc.kora.SteamBus \
  /inc/kora/SteamBus/SteamClient0 \
  inc.kora.auth.TwoFactorFlow \
  SendCode s XXXXX
```

Getting install options

```bash
busctl --user call inc.kora.SteamBus \
  /inc/kora/SteamBus/SteamClient0 \
  inc.kora.plugin.LibraryProvider \
  GetInstallOptions s <appId>
```

Install a game

```bash
busctl --user call inc.kora.SteamBus \
  /inc/kora/SteamBus/SteamClient0 \
  inc.kora.plugin.LibraryProvider \
  Install "ssa{sv}" "<appId>" "/dev/sda1" 2 'os' s windows 'language' s english
```

## Releasing

A push to `main` runs semantic-release, which builds the RPMs and attaches them to the GitHub release. The same workflow then uploads them to the package repository GameOS images read, unless that version is already there (`ci/upload-rpm.sh`). To publish a version that is already released, or to finish a failed upload, run the Release workflow by hand with `version` set, for example `2.0.6`. That run makes no release and no build: it uploads the RPMs of that GitHub release. GameOS's `repo:update` rebuilds the repository index.

## Attributions

- [SteamKit2](https://github.com/SteamRE/SteamKit) is licensed under the [LGPL v2.1](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.en.html)
- [Tmds.DBus](https://github.com/tmds/Tmds.DBus) is licensed under the [MIT](https://github.com/tmds/Tmds.DBus/blob/main/COPYING)
- [DepotDownloader](https://github.com/SteamRE/DepotDownloader) is licensed under the [GPL v2.0](https://github.com/SteamRE/DepotDownloader/blob/master/LICENSE)

## License

Steam Bus is licensed under THE GNU GPLv2. See LICENSE for details.
