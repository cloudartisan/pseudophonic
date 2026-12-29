# Pseudophonic

Turns 5.1 game audio into directional sound across the speakers built into two
or more monitors, in sync. A car overtaking on the right is louder on the right
monitor. Windows 10 and later, 64-bit.

Windows normally plays sound through one monitor at a time. Pseudophonic plays
through all of them at once, and uses the game's surround channels to decide
how loud each one should be.

**Status: first release, not yet tried on real monitors.** Everything is tested
automatically on virtual sound devices, but nobody has listened to it on real
hardware yet. Expect to adjust the delay sliders, and please report what you
find.

## What you need

- Windows 10 or 11, 64-bit.
- Two or more sound outputs. Monitors with speakers connected by HDMI or
  DisplayPort are the usual case, but any Windows playback device works.
- [VB-CABLE](https://www.vb-cable.com), a free virtual sound device. The
  installer offers to fetch it for you.
- An administrator password, once, for the installation.

## Install

1. Download `Pseudophonic-Setup-x.y.z.exe` from the
   [latest release](https://github.com/cloudartisan/pseudophonic/releases/latest).
2. Run it. Windows shows a blue "Windows protected your PC" box because the
   installer is not code-signed. Choose **More info**, then **Run anyway**.
3. Leave "Download and install VB-CABLE" ticked unless you already have it. The installer
   downloads it from VB-Audio, checks the file, and starts VB-Audio's own
   driver set-up. Windows asks whether to trust the driver: choose **Install**.
4. Restart the PC if VB-CABLE was installed. The driver needs it.
5. Start Pseudophonic from the Start menu. The set-up wizard opens the first
   time.

To check the download, compare it with `SHA256SUMS.txt` from the same release:

```powershell
Get-FileHash .\Pseudophonic-Setup-x.y.z.exe -Algorithm SHA256
```

## Set up

The wizard has seven pages. Each one checks its own step and tells you what is
missing.

1. **Welcome.** Confirms VB-CABLE is installed.
2. **Send Windows sound to VB-CABLE.** You make two changes in Windows
   yourself. Pseudophonic never changes Windows sound settings.
   - Press Win+R, type `mmsys.cpl` and press Enter.
   - On the Playback tab, right-click **Speakers (VB-Audio Virtual Cable)** and
     choose **Set as Default Device**. Do not pick "CABLE In 16 Ch".
   - With it still selected, choose **Configure**, pick **5.1 Surround**, and
     click Next until it finishes.
3. **Choose where the sound should play.** Monitors are ticked already. Tick or
   untick any device.
4. **Put them in order.** Arrange the devices left to right as they sit on the
   desk. Each has a Play button so you can tell which is which. A spare speaker
   can be marked "To my left", "To my right" or "Behind me".
5. **Check they play together.** A click plays on every output. If one sounds
   late, move its slider until the clicks land together.
6. **Volume check.** Confirms the Windows volume control still works.
7. **Nearly done.** Choose whether Pseudophonic starts when you sign in.

From then on Pseudophonic sits in the notification area, next to the clock.
Green means running, grey means stopped, amber means something needs attention.
Right-click the icon for presets, settings, and to run set-up again.

Use the normal Windows volume control and keyboard volume keys as before.

### In each game

Set the game's audio output to **5.1** (some games call it Surround or Home
Theatre). A game left on Stereo or Headphones still plays on every monitor, but
with less sense of direction.

### Presets

| Preset | Suits | What it does |
| --- | --- | --- |
| Racing | Driving and flying | Wide, smooth movement between monitors |
| Shooter | First-person games | Sharp left and right, least delay |
| Music | Music and video | Fuller sound from every monitor |
| Custom | Anything | Your own values from the settings window |

## If something is wrong

- **No sound at all.** Check that "Speakers (VB-Audio Virtual Cable)" is still
  the Windows default device. Windows sometimes changes the default after a
  driver update or when a headset is plugged in.
- **Sound from every monitor but no direction.** VB-CABLE is set to stereo, or
  the game is. Repeat step 2 of the wizard and check the game's audio setting.
- **An echo or a hollow sound.** The outputs are out of step. Run set-up again
  from the tray menu and adjust the delay sliders.
- **Sound lags behind the picture.** Pseudophonic adds roughly 50 to 100
  milliseconds. The Shooter preset adds the least.
- **A monitor went quiet after sleeping.** Pseudophonic reconnects by itself
  within a second or two. If it does not, choose Disable then Enable in the tray
  menu.
- **Headset.** Choose Disable in the tray menu and pick the headset as the
  Windows default device. Reverse both steps afterwards.

To send a report, choose **Save diagnostics log** in the tray menu and attach the
file to a [new issue](https://github.com/cloudartisan/pseudophonic/issues).
The same report from a command prompt:

```powershell
& "C:\Program Files\Pseudophonic\Pseudophonic.exe" --diagnose "$env:USERPROFILE\Desktop\pseudophonic.txt"
```

Other switches: `--list-devices`, `--version`, `--help`.

Settings are kept in `%AppData%\Pseudophonic`. Logs are in
`%LocalAppData%\Pseudophonic\logs`.

## Known limitations

- **Not yet heard on real monitors.** Timing and panning are tuned by
  measurement on virtual devices. Expect to use the delay sliders.
- **The PC may not go to sleep by itself** while Pseudophonic is enabled,
  because it keeps sound streams open. Choose Disable in the tray menu, or put
  the PC to sleep by hand.
- **Windows may freeze the Pseudophonic window for a moment** while a sleeping
  monitor wakes.
- **Mixing device types** (a monitor and a USB or Bluetooth speaker) can leave
  them a few milliseconds apart until the delay slider is adjusted.
- **Moving a delay slider** interrupts the sound for about a second.
- **"No sound, green icon" after installing.** Run the Pseudophonic installer
  again and restart Windows. It repairs a VB-CABLE setting that sound capture
  depends on.

## Uninstall

Use **Settings, Apps** and remove Pseudophonic. Then set your usual device as
the Windows default again.

Uninstalling leaves VB-CABLE in place, because other programs may use it. To
remove it, run `VBCABLE_Setup_x64.exe` from the VB-CABLE download and choose
Remove Driver.

## Installer switches

The installer accepts the standard Inno Setup switches (`/SILENT`,
`/VERYSILENT`, `/LOG=file`) and two of its own:

- `/SKIPVBCABLE`: never download or install VB-CABLE.
- `/INSTALLVBCABLE`: in a silent install, install VB-CABLE if it is missing.
  Windows still shows its driver prompt.

"Start when I sign in" set by the installer applies to every account on the PC.
Run the installer again and untick it to turn it off.

## How it works

Windows sends all sound to VB-CABLE, set to 5.1. Pseudophonic records that
device, mixes the six channels down to a stereo pair for each output according
to where the output sits, and plays the result on every output at once. Sound
cards run at very slightly different speeds, so each output has a small buffer
and a resampler that keep it level with the others.

It works with any number of outputs. With two or three, surround channels fold
into the outer outputs. With four or five, the outer outputs carry the surround
channels. A device marked as beside or behind you carries surround only.

## Build from source

Needs the .NET 10 SDK. The core library and its tests run on any platform. The
app builds anywhere but runs only on Windows.

```bash
dotnet build Pseudophonic.slnx -c Release
```

```bash
dotnet test Pseudophonic.slnx -c Release
```

`tools/Build-Installer.ps1` builds the installer on Windows with Inno Setup 6.5
or later. Pushing a tag of the form `v1.2.3` builds and publishes a release.

## Credits and licence

Pseudophonic is released under the [MIT licence](LICENSE).

Pseudophonic relies on [VB-CABLE](https://www.vb-cable.com) as its virtual audio
device. VB-CABLE is donationware from VB-Audio; all participations are welcome.
VB-CABLE is not part of Pseudophonic and is downloaded from VB-Audio during
installation.
