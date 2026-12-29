# Sparehost for Windows

Virtual machines in tabs, for Windows 11. One window, one tab per machine, and a `sparehost` command that does nearly
everything the window does. It is the Windows edition of [Sparehost for the Mac](https://github.com/badsoorat/sparehost)
and [Sparehost for Ubuntu](https://github.com/badsoorat/sparehost-ubuntu).

Version 0.1.0 is the first version, and it is **not released yet**: the Setup files go on the releases page once it has
run on a real PC. Until then you can build them yourself with `scripts/build-setup.ps1`. Read
"[What was tested](#what-was-tested)" before you rely on it.

## What it does

This is what it is built to do. So far only an Ubuntu machine has run, slowly, in a test Windows on Arm. The rest is written
and tested in parts, and nothing here has run on a real PC yet: see "[What was tested](#what-was-tested)".

- **Ubuntu machines.** Pick 26.04 or 24.04 and press Create. Sparehost downloads Canonical's own image, installs it
  with no window and no questions, and signs in by itself.
- **Windows 11 machines** from your own Windows disc file (or Microsoft's download), installed hands-off. You need your
  own license. A Windows made here has no security chip (TPM) and no Secure Boot, because QEMU can't offer them on
  Windows: Microsoft doesn't support that, may hold back some updates, and a few apps and games won't start.
- **Android phones** on Intel and AMD computers, with Google's own Android Emulator and Google Play. You read and
  accept Google's terms in the window first. Google has no emulator for Arm computers running Windows, so Sparehost
  says so there.
- **macOS and iPhone machines, experimental** and never started on a real PC, on Intel and AMD computers, through
  tools you install yourself. See "[macOS and iPhone: experimental](#macos-and-iphone-experimental)".
- Per machine: shared clipboard (text and pictures; on a phone only text) while it is open in the window, sound,
  microphone (off until you turn it on), memory and storage, "passwordless" and "keep awake" switches. A phone's camera
  uses this computer's webcam (off until you turn it on).
- Updates: checked once a day, installed when you quit, and only if Sparehost's maker signed them. See "Updates".

## What your computer needs

- **Windows 11, Home or Pro**, on an Intel, AMD or Arm processor. An Arm computer needs version 24H2 with the updates of
  May 2025 (build 26100.4061) or later: older ones can't run machines this way.
- **Virtualization on.** On most computers it is. If not, it is a switch in the computer's own firmware settings, which
  open as it starts (Intel VT-x, AMD-V or SVM).
- **Windows Hypervisor Platform**, a part of Windows that is off at first. Sparehost offers to turn it on; Windows asks
  for an administrator, and the computer has to restart once. You can also turn it on yourself in "Turn Windows
  features on or off".
- **[QEMU](https://www.qemu.org)**, a free program that runs the Ubuntu and Windows machines. It is not inside
  Sparehost. When it is missing, Sparehost offers to get it with Windows' own installer, winget. Android phones don't
  need it.

`sparehost doctor` says which of these are ready. A computer that is a virtual machine itself may not be able to run machines: the computer it runs on has to allow that.

## Install

There is no release yet (see the top of this page), so the download link below shows nothing until 0.1.0 is released.

1. Download the Setup file for your processor from the
   [latest release](https://github.com/badsoorat/sparehost-windows/releases/latest):
   `Sparehost.App-win-x64-Setup.exe` for Intel and AMD, `Sparehost.App-win-arm64-Setup.exe` for Arm.
2. Open it. Windows may say **"Windows protected your PC"**, because Sparehost has no paid certificate that tells
   Windows who made it. Click **More info**, then **Run anyway**. To be sure the file is the one from this page first,
   compare its checksum with its line in `checksums.txt`, which is beside it in the release:
   `Get-FileHash .\Sparehost.App-win-x64-Setup.exe` (capital or small letters don't matter).
3. Sparehost installs for you only, needs no administrator, and opens. It is in the Start menu.

A terminal opened after that knows the `sparehost` command. The Portable zip in the release runs without installing, but
puts nothing in the Start menu and no command in the terminal.

To remove it: Settings, Apps, Installed apps, Sparehost, Uninstall. Your machines stay; see "Where things are".

## The command

```powershell
sparehost doctor                        # what this computer still needs
sparehost create work --ubuntu          # make a machine
sparehost ls                            # list them
sparehost start work                    # start it without a window
sparehost action work screenshot --output shot.png
sparehost action work type "hello"
sparehost set work memory 6             # also: storage, clipboard, sound, microphone...
sparehost settings work
sparehost stop work
sparehost updates
```

Answers are JSON, so scripts and AI agents can read them. `sparehost help` lists everything. The words are the same as on
the Mac and on Ubuntu.

## Updates

This is how updates work once there are releases; none has come from this repository yet.

Sparehost looks at this repository's releases once a day, downloads a newer version quietly, and installs it when you
quit. It never starts itself again, and it waits while a machine is on or being made. Both switches are in Settings, and
in the terminal: `sparehost set check-updates off`, `sparehost set install-updates off`. An Arm computer only ever gets
the Arm version, an Intel or AMD one only theirs.

[Velopack](https://velopack.io) does the installing. What is checked before an update is used:

- The list of versions and the update come from GitHub over HTTPS.
- The file must have the size and the checksum that the list says, and be under 500 MB. An update is about 80 MB.
- It must be signed with Sparehost's own key, the same one as on the Mac and Ubuntu (Ed25519). The app carries the public
  half, [`packaging/update-key.pem`](packaging/update-key.pem), and checks the whole file.
- Inside the signed file it must say that it is Sparehost for Windows, the version that the list offered, newer than the
  one you have, and for your kind of computer. So another real Sparehost file can't be passed off as an update.

All of this happens before anything is taken out of the file, and the last two again right before it is installed. A
file that fails is deleted, and Settings says why.

What is **not** signed: the list of versions, so someone who could change this repository's releases could keep a new
version from you, but not give you a false one. The Setup file isn't signed either, which is why Windows warns about it.
For your first install, compare its checksum with `checksums.txt`.

## Where things are

| | |
|---|---|
| The app | `%LOCALAPPDATA%\Sparehost.App`. Installing and updating replace what is in it |
| Your machines and settings | `%LOCALAPPDATA%\Sparehost`, or the folder `SPAREHOST_HOME` names. Removing the app leaves it; delete it yourself if you want the space back |
| Google's Android Emulator | `%LOCALAPPDATA%\Android\Sdk`, the place Android Studio uses too |
| The `sparehost` command | The app's own folder, which Setup adds at the end of your own PATH, and Uninstall takes off again. A PATH that isn't stored as text is left as it is |
| The updater's log | `%LOCALAPPDATA%\velopack`. Uninstall leaves it |

## What was tested

Tested by the maker in one place: a Windows 11 Pro **Arm** computer that is itself a virtual machine. Windows Hypervisor
Platform is off there and may not work inside a virtual machine; it was never turned on. QEMU can imitate a processor in software instead, very slowly, and that is how the one Ubuntu
machine ran. No one has tried Sparehost on a real PC yet.

| | On that Arm virtual machine | On a real PC |
|---|---|---|
| Setup file for Arm: installs for one person, no administrator box, app opens | Seen | |
| Setup file and Portable zip for Intel and AMD | Built, never run | |
| Portable zip for Arm: unpacked, opened, an update installed at quit, nothing left in the Start menu or PATH | Seen once, with a test key | |
| `sparehost` answers in a new terminal (Command Prompt and PowerShell) | Seen | |
| A signed update is found in a test folder or on a test web server, downloaded, and installed at quit; nothing starts again | Seen, with a test key | |
| With "install updates" off, or while a machine is being made, quitting installs nothing | Seen | |
| An update with no signature, with another key's, or changed after signing is refused and deleted | Seen, with a test key | |
| A downloaded update that is changed on the disk before you quit is refused and deleted | Seen, with a test key | |
| A real, signed update for another processor under this one's name is refused and deleted | Seen, with a test key | |
| An older version under a new name, or a file far too large, is refused | Seen in a test program, not in the app | |
| A damaged download is refused, and called damaged | Seen | |
| An update from this page | Never tried | |
| Uninstall removes the app, its Start menu entry and its PATH entry, and keeps the machines' folder | Seen | |
| "Windows protected your PC" steps | Not seen: the Setup file was not downloaded with a browser | |
| Turning on Windows Hypervisor Platform from Sparehost | Never tried | |
| A machine of any kind with Windows Hypervisor Platform, at full speed | Never run | |
| Getting QEMU from Sparehost | Never tried | |
| Ubuntu 26.04 machine for Arm | Made once by the `sparehost` command (68 minutes), then run in the app: desktop, mouse, keys, picture, full screen, shut down, turn off. Only with QEMU's software imitation | |
| Ubuntu 24.04 machine, or any Ubuntu machine for Intel and AMD | Never made or run. For Intel and AMD, only the firmware's first screen started and took keys | |
| Windows 11 machine | Never made or run. Only the firmware's first screen started and took keys | |
| Android phone | Never run: Google has no emulator for Arm Windows | |
| Sound | The machine started with it on, and was turned off before Ubuntu's desktop came up. Nobody listened to it | |
| Shared clipboard, microphone, webcam | Never tried with a machine | |

`scripts/prove-on-pc.ps1` tries the empty column on a real PC. It asks before each change and writes a report.
Its first part (install, `sparehost doctor`) was run on the Arm virtual machine; its machine steps only against a stand-in for
the `sparehost` command. The report leaves out your name, this PC's name and the names of your own machines. If the script
stops half way it shuts down the machine it started, or says that it is still on.

## Known limits

- A Windows disc file may be refused if its folder or its name has letters outside A to Z. Sparehost then says so, and to
  move the file.
- A machine that was started in a terminal can be asked to shut down from the window, but not turned off by force there.
  `sparehost stop NAME --force` in the terminal does that.
- If you open Sparehost again in the seconds after quitting while an update goes in, it may close by itself. Open it
  again.
- Demo mode (`SPAREHOST_DEMO`) is only for taking pictures of the app. Its machines are not real.
- `SPAREHOST_QEMU_ACCEL=tcg` is for tests only: QEMU then plays the processor itself, machines run many times slower, and
  the window no longer says that Windows Hypervisor Platform is missing (`sparehost doctor` still does). Don't set it on
  a computer you use.

## macOS and iPhone: experimental

**Experimental. Never started on a real PC.** This part is in the code since 30 December 2026 and not in any Setup file. It
has not been tried on an Intel or AMD computer yet. It was written from reading each tool's own source and tested only against
stand-in scripts that answer the way the tools are documented to. Expect it to fail in ways nobody has seen yet.

What it is:

- Sparehost contains nothing from Apple: no macOS, no iOS, no key, no picture. It contains none of the tools below
  either. You install a tool yourself from its own page. Sparehost then runs that tool's own commands and shows what
  they say. When you press Create, the tool (not Sparehost) downloads Apple's files from Apple to your computer.
- Apple's license allows macOS and iOS only on Apple's own hardware. Running them on a PC is outside that license, and
  that choice is yours. The window shows this notice once and asks before it makes the first one. `sparehost create`
  refuses until a person has agreed in the window.
- The tools are other people's projects: young, unsigned and changing week by week. Sparehost was written for one
  version of each and says so when it finds an older one.
- No App Store and no Apple ID sign-in on the iPhone: the tool has neither. In macOS they were not tried: don't
  expect them to work.
- Only on an Intel or AMD processor. On an Arm computer the two choices are greyed out with the reason.

| Machine | The tool you install | What happens |
|---|---|---|
| macOS 14, 15 or 26 | `reims-ctl`, version 2026-12-28 or newer, from <https://github.com/steelbrain/reims-vgpu> | Sparehost checks the computer (80 GB of free disk space, 8 GB of memory or more), has the tool download macOS's installer and make the machine, and starts and stops it. Apple's installer then needs you: four steps, shown in the window. Windows Hypervisor Platform must be on, as for the other machines. |
| iPhone (real iOS, not a simulator) | `vphone-windows`, 0.6.1 (0.5.69 at least), from <https://github.com/atomsprout/vphone-windows> | Sparehost links a phone you made in the tool, or has the tool make a new one (about 14 GB from Apple; Sparehost asks for 80 GB of free disk space first). The tool accepts 16 GB of memory at the least, and only NVIDIA graphics cards are reported to work with it. |

What each has. "Built" means the code and its tests exist; none of it has met the real tool.

| | macOS | iPhone |
|---|---|---|
| Screen | In the tool's own window, not in a Sparehost tab | The same |
| Shared clipboard | None: `reims-ctl` has no clipboard sharing | Built: text only, both ways, off until you turn it on |
| Sound | Built: on or off, from the next start | Always on: the tool has no switch |
| Microphone | Built: off until you turn it on, from the next start | None: the tool's sound device has no input |
| Camera | Built: off until you turn it on, at once | None: the tool has no camera |
| Setup by itself | Part: download and machine yes, Apple's installer needs you | Built: the tool makes a new phone, or you link one |
| Memory, processors | Built: from the next start | Built: given to the tool at every start; 8 GB at least |
| Storage | Built: chosen when made, can be raised later (macOS then needs three commands typed inside it) | None: the tool makes every phone with 64 GB |

Not yet: the screen inside a Sparehost tab, typing and clicking from `sparehost action`, a clipboard for macOS,
pictures on the iPhone's clipboard.

```powershell
sparehost create mac --macos --version tahoe --memory 8 --disk 128
sparehost start mac                            # opens in reims-ctl's own window; then do the four steps
sparehost ask mac finish-install               # after you see the macOS desktop
sparehost create phone --ios --device iPhone17,3   # have the tool make a new iPhone 16
sparehost create phone2 --ios --phone D:\phones\work  # or link a phone you made in the tool
sparehost start phone
sparehost stop phone
```

For developers: `SPAREHOST_REIMS_CTL` and `SPAREHOST_VPHONE` say where a tool is (the tests point them at the stand-ins
in `tests/standins/`). `SPAREHOST_TEST_PRETEND_X64=1` makes Sparehost treat an Arm computer as Intel/AMD, only so the
screens can be looked at there. It makes nothing work, and it also changes which files the other machine types
fetch: don't set it on a computer you use.

## Good to know before you trust a machine

- A machine uses QEMU's built-in network. A program inside a machine can reach network services that run on this
  computer, also those that listen only for this computer itself (from inside, this computer is 10.0.2.2). Don't run
  software you don't trust inside a machine while this computer runs local services that need no password. Google's
  Android emulator works the same way.
- Removing or updating the app ends every program that runs from its folder. Shut machines down before you uninstall.

## Build it yourself

On Windows 11 (Arm or x64) with the [.NET 10 SDK](https://dotnet.microsoft.com/download), in PowerShell, from this folder:

```powershell
& ([scriptblock]::Create((Get-Content -Raw scripts\build-setup.ps1)))
```

That one line makes the Setup files, the Portable zips and the update files for both processors in `dist`, with their
checksums. The first time it gets Velopack's packing tool from nuget.org into `.tools`. A copy you build takes updates
only from Sparehost's maker, unless you put your own public key in `packaging/update-key.pem`. The tests:

```powershell
dotnet test tests\Sparehost.Engine.Tests
```

Each release needs a higher version with three numbers in `Directory.Build.props`, and a `RELEASE-NOTES-VERSION.md`. The
build ends with the names of the two packages to sign. Until they are, the lists that installed copies read are called
`releases.….json.unsigned`. For each package, on the Mac that has the key, with Sparkle's `sign_update`:

```sh
sign_update --account sparehost -p PACKAGE.nupkg > PACKAGE.nupkg.sig
```

Put the two `.sig` files into `dist` and run the build line again with `-Finish` after it. It checks each signature, and
that the package trusts Sparehost's key, before it gives the lists their real names. Then upload the files in `dist`
whose names have `win-arm64` or `win-x64` in them, the `.sig` files too, and `checksums.txt`.

To try updates out without the key, build with `-TestKey YOUR_PUBLIC_KEY.pem`. Such a copy is called "Sparehost TESTKEY",
its files have `testkey` in their names, and it only finds updates that have it too.

## Credits

See [NOTICE.md](NOTICE.md).

## License

MIT. See [LICENSE](LICENSE). The parts from Microsoft that are inside the Setup file have Microsoft's own terms; NOTICE.md
says which.
