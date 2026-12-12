# AndyAudio

Play your PC's sound on two or more Bluetooth speakers or headphones at once, in sync, on Windows 11.

- One ~25 KB `AndyAudio.exe`. No install, no drivers, no runtime to download (it uses the .NET Framework built into Windows).
- Works with anything Windows lists as a sound output: Bluetooth, USB, HDMI, virtual cables.
- A volume slider and a delay setting for each speaker.

## Use it

1. Pair and connect your Bluetooth devices in Windows Settings.
2. Download `AndyAudio.exe` from the [latest release](../../releases/latest) and run it. Windows SmartScreen may warn about
   an unsigned app: **More info > Run anyway**.
3. Tick the speakers to play on.
4. **Spare output to borrow:** pick an output you aren't listening to, like laptop speakers or a monitor. While AndyAudio
   runs, Windows plays into it (muted), and AndyAudio sends that same sound to every ticked speaker at the same moment.
5. Press **Start**. Leave the window open (minimise it) while you listen. **Stop** or closing the window puts your
   Windows output and the spare output's mute back the way they were.

The bar next to the buttons shows whether Windows' sound is reaching AndyAudio. If it moves but a speaker is silent,
check that speaker's own volume in Windows. If it stays empty while something is playing, restart the app that is playing
(a few apps keep using the old output). A Bluetooth headset can appear twice: tick the plain one, not "Hands-Free".

**Still silent?** Press **Copy info** while it is running and something is playing, then paste the text into a
[new issue](../../issues/new). It lists the devices, their Windows volume and mute, and what AndyAudio sent to each speaker.

While it runs, AndyAudio turns the spare output up to 100% (it is muted, so you hear nothing from it) because Windows
scales the captured sound by that output's volume; a spare left at a low volume used to make every speaker quiet or
silent. The old volume comes back on Stop.

AndyAudio keeps the spare output muted the whole time (Windows unmutes an output when you change its volume, so AndyAudio
mutes it straight back). Your keyboard volume keys and the taskbar slider then act as a master volume for all the
speakers. Volume sliders and delays work while it's playing. If a speaker turns off, the rest keep playing. If you connect a
device after opening the app, press **Refresh devices**.

### Lining up different speakers

Bluetooth itself always lags 150 to 300 ms behind the PC (the radio link and the speaker's own buffering), with or
without AndyAudio; that's why video can look slightly ahead of the sound. AndyAudio adds about 40 ms on top.

Identical speakers play in step on their own. Different models have their own Bluetooth delay (often 100 to 300 ms), so
if one sounds behind, raise **Delay (ms)** on the *other* ones until the echo disappears.

If AndyAudio is force-closed (Task Manager) while running, pick your normal output again from the speaker icon on the
taskbar and unmute the spare output.

## Build it yourself

Run `build.bat`. It compiles `AndyAudio.cs` with the C# compiler that ships with Windows.

`test\run.bat "<spare output>" "<speaker>" ["<second speaker>"]` plays test tones on outputs nobody is listening to and
checks level, volume, delay, that two speakers stay in step, and that Windows' output and mute are restored.

## How it works

Windows Audio Session API (WASAPI) loopback capture of the muted spare output (loopback ignores mute), written in shared
mode to each speaker. Each speaker's buffer is steered, using its device clock, so every sample plays a fixed time after
it was captured; clock drift is corrected by dropping or repeating a few samples at a time, which can't be heard.
