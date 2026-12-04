# Application updates

[Русский](../ru/updates.md) · [Documentation](index.md)

By default, MegaProxy checks GitHub Releases daily. Disable automatic checking or
use **Check now** in **Settings → Application updates**. Discovery and download
are separate actions; the release link opens the changelog on GitHub.

Enable **Download updates through proxy** to use the connected profile for both
checks and downloads. Connect first when using this option.
Only one downloaded update is retained. Installation verifies the signed update
manifest and the package hash.

## Automatic installation and Nightly

Automatic installation is opt-in separately for Stable and Nightly. By default,
it waits until disconnected. **Allow installation while connected** permits a
temporary interruption and system routing. Connecting and disconnecting are never
interrupted. Turning off automatic checks also disables automatic installation.
These permissions are local: configuration imports and subscriptions cannot enable them.

The interface must be running, including in the tray. An elevated client can
install automatically; otherwise the verified download awaits manual confirmation.
Automatic installation never restarts Windows.

**Use Nightly builds** selects signed development builds from main after successful
CI, at most one changed build per UTC day. Actions artifacts last 30 days; the index
is in `published/github-nightly`. Downloads use nightly.link and the signed manifest
is verified before installation. Corresponding source is included as a separate
artifact. Nightly builds are not stable GitHub Releases and are not sent to WinGet.
Versions use `X.Y.Z.N`, where N is the first-parent commit count. Switching to Stable
waits for a newer stable release and never downgrades. Missing or expired artifacts
are reported as unavailable update files.

| Running mode | Installation choices |
| --- | --- |
| Application | Now or at the next application launch |
| Windows service | Now without reboot, at the next computer boot, or reboot now |

Updating now interrupts proxy service temporarily; connections follow the system
route during the update. Deferred installation keeps the current version until
the chosen trigger. Boot-time service updates run before the updated service starts.

## Permanent download link

Share this link without embedding a release version:

**[WindowsMegaProxy-setup.exe](https://github.com/andre487/WindowsMegaProxy/releases/latest/download/WindowsMegaProxy-setup.exe)**

The link selects the latest published release. For a fixed version, use an asset
from a specific [release](https://github.com/andre487/WindowsMegaProxy/releases).

If in-app updating is unavailable, download Setup and install over an existing
WiX/Burn installation with the same scope. Existing profiles and settings are preserved.
For the one-time Inno Setup transition, see [Installation](installation.md).
