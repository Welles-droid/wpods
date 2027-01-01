# Changes in this fork

Fork of [FPNDev/wpods](https://github.com/FPNDev/wpods), based on commit `30dc36d` (v0.4.5 plus the case popup). Modified by [Welles-droid](https://github.com/Welles-droid) since 2026-12-29. License: GPL-3.0, like the original.

## What it adds

**Automatic switching** (off by default, in Windows settings) between this PC and an Apple device that uses the same AirPods:

- The AirPods stay connected to both devices at once.
- When this PC starts playing, it takes the AirPods over without reconnecting: about 2 seconds, 1 of them to ignore short notification sounds.
- When the other device starts playing or asks for them, this PC gives them up at once and pauses its media.
- Nothing is taken over while the AirPods report a call on the other device, or while they are not worn.
- A banner at the top of the screen shows where the AirPods went. When they moved to the other device, its button takes them back and resumes what was paused.
- **Start at 70% volume** (off by default): the AirPods get a fixed volume and are unmuted when they connect or move here, instead of bringing the other device's volume along. Another level: `connectVolume` under `ui` in `settings.json`.
- Sound that was already playing never takes the AirPods back: this PC has to be quiet for 5 seconds and start again.

## How it works

| Part | Change |
| --- | --- |
| Device ID (`HostIdentity.cs`) | AirPods keep a second device only for hosts whose Bluetooth Device ID names Apple. The service changes the vendor in Windows' answer from Microsoft (`0006`) to Apple (`004C`), only on links to AirPods and only while the setting is on. |
| Order of channels (`HciProxy.Identity.cs`) | AirPods read the Device ID right after connecting. The service opens its own channels (AAP, Hands-Free) once they have read it. Opened about 0.1 s earlier, they were not counted by AirPods that did not remember this PC as an Apple device, and those hung up after 36 s. |
| ATT channel (`HciProxy.Att.cs`) | When the AirPods start the connection, they open a channel (ATT, L2CAP PSM `0x1F`) that Windows leaves unanswered for 15 s. They held back their settings meanwhile and hung up after 31 s. The service accepts the channel and answers it. |
| Hands-Free (`HciProxy.Voice.cs`, `HandsFreeAg.cs`) | AirPods hang up after about 30 s on such a host if it refuses Hands-Free. The service keeps its own Hands-Free session open, without call audio. Windows' Hands-Free stays off. Recent firmware sends its battery report there without a line end; it is answered too, or the AirPods close Hands-Free every 10 s while the app is not running. |
| Coming back (`SmartRouter.cs`) | When this PC joins while an iPhone is connected, the AirPods keep both. The other way round, with this PC there first and alone, they let it go as soon as the iPhone connects (HCI reason `0x14`). WPods then connects again after 4 s as the second device, and this PC plays on unless the iPhone plays; at most twice within 2 minutes. From then on both stay, also when one of them leaves and comes back, until the AirPods are in their case. |
| Audio stream (`HciProxy.Avdtp.cs`) | AirPods suspend this PC's stream when they play the other device, after which Windows sends nothing more. The service answers the suspend itself, drops the audio meanwhile, and starts the stream again on takeover. |
| Routing (`SmartRouting.cs`, `SmartRouter.cs`) | Ownership and the messages between the connected devices (AAP `0x06`, `0x0E`, `0x10`, `0x11`, `0x2E`). |
| Playback detection (`SmartSwitch.cs`, `PlaybackEdge.cs`) | Level of the default output, only while there is something to take over. |
| VoiceMeeter (`VoiceMeeter.cs`) | VoiceMeeter opens the AirPods in exclusive mode, where Windows' meter reads 0. The level of the bus that plays on them is read through its Remote API instead. |
| Low latency (`LowLatencyKeepAlive.cs`) | The keep-alive sound stops while the other device has the AirPods. |
| Banner (`osd.tsx`, `TrayApp.Hotkeys.cs`) | The hotkey notification window, at the top of the screen, with a take back button. The device name comes from the other device's messages. |
| Heart rate (`SmartRouter.cs`) | With two devices the AirPods give their sensors only to their owner: starting heart rate claims the ownership first, unless the other device plays or the mic is on. |
| Mic (`MicPipeline.cs`) | The mic streams on for 10 s after the last app stopped using it. Opening and closing it in quick succession made one bud drop out or this PC fall silent. |
| Stream restart (`HciProxy.Avdtp.cs`) | A stream start the AirPods refuse or do not answer is tried again up to 4 times. |
| Recorder (`HciProxy.Trace.cs`) | Writes the messages of the first 60 s of each connection to `service.log`, without audio, pairing and keys. It showed the causes of the hang-ups after 31 s and 36 s. |
| Logs | Up to 100 MB per log. Each AirPods connection logs its length, who ended it and a summary; messages from the other device and sound on this PC are logged in plain text. |
| Updates (`Updater.cs`) | Checks this fork's releases, so an original release never replaces it. |

## Known problems

- When this PC is connected first and alone and another device connects, the sound stops once for a few seconds (see *Coming back*).
- AirPods hold two devices. With a third one nearby, for example an iPad next to an iPhone, they let this PC go. On the third device, set *Connect to This iPad* (or iPhone) to *When Last Connected* in the AirPods settings.

## Tested

AirPods Pro 3, iPhone, Windows 11, TP-Link USB adapter (`2357:0604`), VoiceMeeter Potato:

- Connections the AirPods start: before the ATT channel was answered 5 of 7 dropped, most after about 31 s. With it answered 4 of 4 stayed.
- Connections this PC starts to AirPods that do not remember it as an Apple device: with the channels opened too early 8 of 8 dropped, most after about 36 s. In the right order 4 of 4 stayed, each watched for at least 46 s.
- iPhone to PC: 1.9 seconds from the start of the sound to the AirPods playing it. PC to iPhone: about 0.6 seconds.

Not tested yet: coming back while music plays, calls on the other device, pausing media players on this PC, sleep and restart, other AirPods models.

## Risks

The Apple Device ID is not something Apple supports, and a firmware update can end it. Turn **Automatic switching** off and reconnect the AirPods to go back to the original behavior.

## Credits

- [WPods](https://github.com/FPNDev/wpods) by FPNDev (GPL-3.0)
- [LibrePods](https://github.com/kavishdevar/librepods) by Kavish Devar (GPL-3.0): the Device ID finding and the smart routing messages
