# AndyAudio

Play your PC's sound on two or more Bluetooth speakers or headphones at once (or any mix of outputs) on Windows 11.

- One 17 KB `AndyAudio.exe`. No install, no drivers, no runtime to download (it uses the .NET Framework built into Windows).
- Works with anything Windows lists as a sound output: Bluetooth, USB, HDMI, virtual cables.

## Use it

1. Pair and connect your Bluetooth devices in Windows Settings.
2. Download [`AndyAudio.exe`](AndyAudio.exe) and run it. Windows SmartScreen may warn about an unsigned app: **More info > Run anyway**.
3. **Take the sound from:** the device Windows plays to (your default output is picked for you).
4. **Also play it on:** tick the other devices.
5. Press **Start**. Leave the window open (minimise it) while you listen.

Each device keeps its own volume in Windows' volume mixer. If a speaker turns off, the rest keep playing. If you connect a device after opening the app, press **Refresh devices**.

### Getting the speakers in sync

Bluetooth adds its own delay, and AndyAudio adds about 40 ms more. Two identical speakers therefore play slightly
out of step when one of them is the source. Best setup: make a device you aren't listening to the Windows default output
(for example a monitor with its volume at zero, or [VB-Audio Virtual Cable](https://vb-audio.com/Cable/)'s "CABLE Input"),
choose it as the source, and tick every Bluetooth device. That way they all go through the same path.

## Build it yourself

Run `build.bat`. It compiles `AndyAudio.cs` with the C# compiler that ships with Windows.

`test\run.bat "Steam Streaming Speakers" "CABLE Input" "CABLE Output"` plays a test tone on the first device, routes it
to the second, and checks that it arrives on the third (needs VB-Audio Virtual Cable or a similar loop).

## How it works

Windows Audio Session API (WASAPI) loopback capture of the source device, written in shared mode to each chosen output.
Windows converts the sample rate and channels for each output.
