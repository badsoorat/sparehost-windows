# Notices

## Sparehost for the Mac and terminal-mac

This is the Windows edition of [Sparehost](https://github.com/badsoorat/sparehost), which began as
[terminal-mac](https://github.com/govijr/terminal-mac) by Govijr, under the MIT license kept in [LICENSE](LICENSE).
The command's words, the machine files, the helpers that run inside a machine and the wording follow the Mac app.

## What is inside the Setup file

Each license's text is in the `licences` folder beside the installed app, except the Windows SDK's: Microsoft's package has
only a link to it, which is in the table.

| | Version | License |
|---|---|---|
| [.NET](https://github.com/dotnet/runtime) runtime | 10.0.16 | MIT, with the notices of the parts it uses |
| [Windows App SDK](https://github.com/microsoft/windowsappsdk): WinUI, Foundation, InteractiveExperiences | 2.7.2 | Microsoft Software License Terms, Microsoft Windows App SDK (not open source; may be passed on inside an app) |
| [WebView2](https://aka.ms/webview) loader and .NET parts, which WinUI brings along. Sparehost shows no web pages | 1.0.3719.77 | BSD 3-Clause, Microsoft Corporation |
| Windows SDK for .NET (`Microsoft.Windows.SDK.NET.dll`, `WinRT.Runtime.dll`) | 10.0.19041.57 | [Microsoft's Windows SDK license](https://aka.ms/WinSDKLicenseURL) |
| [Velopack](https://github.com/velopack/velopack): installer and updater, with its `Update.exe` | 1.2.161 | MIT |
| [Bouncy Castle](https://github.com/bcgit/bc-csharp) (`BouncyCastle.Cryptography`): checks the updates' signatures | 2.7.0 | MIT; its Bzip2 part Apache 2.0 |
| [Protocol Buffers](https://github.com/protocolbuffers/protobuf) | 3.37.1 | BSD 3-Clause |
| [gRPC for .NET](https://github.com/grpc/grpc-dotnet) | 2.84.0 | Apache 2.0 |
| [Microsoft.Extensions](https://github.com/dotnet/runtime) DependencyInjection.Abstractions and Logging.Abstractions | 8.0.1 | MIT |

Also inside: code generated from `emulator_controller.proto` of the Android Open Source Project, Apache 2.0, used to talk
to Google's Android Emulator. The file is in `src/Sparehost.Engine/Android/Protos/` with its own notice.

## What Sparehost uses from your computer

QEMU, with the firmware that comes with it, is not inside Sparehost. It is a program of its own, under the GNU General
Public License version 2, and comes from its own installer when you say yes. Windows Hypervisor Platform is a part of
Windows.

## What Sparehost downloads, and from where

- Ubuntu: Canonical's cloud image from `cloud-images.ubuntu.com`, checked against Canonical's own checksum list.
- Android: Google's Android Emulator, its platform-tools (`adb`, which Sparehost uses to talk to the phone) and a system
  image, from Google's own servers (`dl.google.com`), each checked against Google's list, only after you have read and
  accepted Google's terms.
- Windows: only from Microsoft's own servers, or your own disc file. Windows' drivers for virtual hardware come from
  the [virtio-win](https://github.com/virtio-win/virtio-win-pkg-scripts) project's own disc on `fedorapeople.org`,
  each file checked against a checksum kept in Sparehost.
- Updates: from this repository's releases, each checked against the size and checksum in the release's list and against
  Sparehost's own signature.

## Trademarks

Windows is a trademark of the Microsoft group of companies. Ubuntu is a trademark of Canonical Ltd. Android and Google
Play are trademarks of Google LLC. Mac, macOS and iOS are trademarks of Apple Inc. Sparehost is not made by, or
affiliated with, any of them.
