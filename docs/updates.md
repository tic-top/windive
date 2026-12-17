# Windive desktop updates · 桌面更新

Both clients check the **same stable GitHub Release** in `tic-top/windive`. They never need access to the build repository. GitHub Pages serves the website only. A tag, a branch push, or a ZIP on its own cannot update an installation.

两个客户端都从 Windive 最新稳定版读取清单，不读开发仓库，也不依赖 Pages。每次稳定发布须同时包含两端文件。没有内置更新器的旧版本需要手动安装一次。打包和签名在本地完成，以下命令不会推送源码、创建标签、上传或发布。

| Platform | Feed under `https://github.com/tic-top/windive/releases/latest/download/` | Verification |
| --- | --- | --- |
| macOS | `appcast.xml` | Sparkle checks the signed feed, bundle identifier and Ed25519 signature of the ZIP before extraction. It compares `CFBundleVersion`, not the display version. |
| Windows x64 | `releases.win.json` + `releases.win.json.sig` | The client verifies the exact feed bytes with ECDSA P-256 / SHA-256 (base64 DER signature), then Velopack verifies the full package against its signed SHA-256. |

The installed apps check about every six hours. Right-click the menu bar or tray icon to check manually. Finish any active session before choosing **Restart and Update**. Sparkle may also install a staged update on normal quit. Windows portable builds link to the release list instead. Checks contact GitHub, not the realtime endpoint. If the feed is missing or fails verification, keep the existing installation and retry after checking the release assets.

## Signing identity

For an existing distribution, **reuse the original keys**. Back up the private directory securely; a replacement key cannot authorize updates for installed clients. Never put private keys in Git, build outputs or release assets. The signing machine uses `WINDIVE_KEYS_DIR` or `~/.config/windive/signing`. Windows build machines need only the public key in the repository.

For a **new independent fork only**, run `node tools/init-update-keys.mjs` once with an empty private directory outside the checkout. Copy only `macos-public.txt` and `windows-public.pem` into `updates/`, change the release URLs in both clients and the packaging tools, and use your own application identifiers. Decide on these values before distributing the first installer.

## Prepare a stable release locally

Build both platforms from the same reviewed source revision. Choose a new `x.y.z` version and a strictly increasing positive Mac build number. The following values illustrate the format, not a published version. Use fresh directories.

**Windows** — in a VS 2022 x64 Native Tools prompt, after the [synthetic probes](../CONTRIBUTING.md#windows):

```cmd
call clients\windows\BuildNative.cmd "%CD%\dist\desktop" --desktop
powershell -NoProfile -File tools\pack-windows-updates.ps1 -DesktopDir dist\desktop -Version 1.2.3 -OutputDir dist\windows-assets
```

Transfer the entire `windows-assets` directory to the signing Mac over a trusted channel. Check the installer and full package against the hashes recorded on the build machine. Never sign an untrusted feed. Preserve the file bytes, including line endings.

**macOS** — after `./build.sh` and the [local checks](../CONTRIBUTING.md#macos), select an installed Developer ID Application identity and an existing `notarytool` keychain profile. `WINDIVE_NOTARY_KEY_CONFIG` can point to a local App Store Connect configuration with `ASC_KEY_ID`, `ASC_ISSUER_ID` and `ASC_KEY_PATH` in place of the profile. The packer submits the signed DMG to Apple, staples the DMG and app, and checks Gatekeeper before creating the Sparkle ZIP and signatures.

```sh
export WINDIVE_MAC_IDENTITY='Developer ID Application: YOUR NAME (TEAMID)'
export WINDIVE_NOTARY_PROFILE='your-existing-profile-name'
tools/pack-macos-updates.sh 1.2.3 123 dist/mac-assets
node tools/prepare-updates.mjs 1.2.3 dist/mac-assets dist/windows-assets dist/verified
```

With neither variable set the Mac packer produces an **ad hoc test build only**. Do not distribute it. Sparkle signatures are not Developer ID signatures. Verify the extracted final app with `xcrun stapler validate`, `syspolicy_check distribution` and `spctl --assess --type execute` before publication. Windows Authenticode signing is separate. Never modify a signed archive. Disclose signing status and confirm third-party terms, including `licenses/SIPSorcery.md`.

Mac 正式包使用 Developer ID Application 身份及已有的钥匙串公证配置或 App Store Connect API 配置。打包脚本提交签名后的 DMG，附上公证票据，再创建 Sparkle 更新 ZIP。手动安装使用 DMG。两项都未设置时生成本地测试包。

## Release checklist

1. Check the public source matches the reviewed build. Prepare the exact tag `v1.2.3` in the **distribution** repository, not the build repository. Use the actual version throughout. Link the matching source archive in the release notes for the AGPL v3 video helper. Verify that the Windows package contains `licenses/NOTICE.txt` and `licenses/TailRemote-AGPL-3.0.txt` as described in [NOTICE](../NOTICE).
2. Only when publication is authorized, attach **all ten files** from `dist/verified` to one release. Include the Mac DMG, Sparkle ZIP, Windows EXE and their `.sha256` files, `appcast.xml`, the versioned `Windive-1.2.3-full.nupkg`, `releases.win.json` and its `.sig`. Keep the filenames and make it the latest stable release once complete.
3. Verify the three stable feed URLs anonymously and test the upgrade from a previous installed build on isolated machines. A prerelease does not drive the stable feed. Do not replace a published asset in place: fix forward with a higher version and build number.

Offline regression checks: `node --test tests/macos-updates.test.mjs` after a Mac build, and `dotnet run --project tests/WindowsUpdates`. These use disposable keys and synthetic data; neither simulates an OS installing a public release.
