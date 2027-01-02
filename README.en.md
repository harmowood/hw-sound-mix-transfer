# HW Sound Mix & Transfer

[日本語](README.md) · English

A virtual audio mixer for Windows that lets you choose which apps hear which sounds. It is designed for calls, game streams, and panel recordings across multiple apps.

> **Early development.** This repository currently contains design documents, a developer tool for test tones, and source code for parts still in development (audio capture and mixing, recording, the user interface, and the virtual microphone driver). There is no mixer app ready for general users, no driver that can be installed on an ordinary PC, and no packaged executable yet.

## Example setup

Imagine playing a game with two guests who use different calling apps. Each guest should hear the other guest without hearing a delayed copy of their own voice. The recording should include everyone. This is the intended routing:

| Source | To call A | To call B | To headphones | To recording |
| --- | :---: | :---: | :---: | :---: |
| Your microphone | Yes | Yes | — | Yes |
| Call A | — | Yes | Yes | Yes |
| Call B | Yes | — | Yes | Yes |
| Game audio | Yes | Yes | Yes | Yes |
| Notifications | — | — | — | — |

A mix that excludes the recipient’s own audio is called **mix-minus**. The mixer will omit unselected sources such as notifications. Sounds played directly by Windows or another app require separate configuration.

## Planned workflow

1. Select running apps and microphones as sources.
2. Adjust levels and mute routes for each destination. Select a dedicated virtual microphone in each calling app.
3. Optionally record the full mix and individual sources, then save the routing for the next session.

Each track represents an app or microphone. The mixer cannot separate speakers already mixed together by one app. Obtain participants’ consent and check each service’s terms before routing or recording calls.

## Development

The first milestone is to record a test signal from a single custom virtual microphone. The project will use C# and .NET for audio processing and settings, WPF for the interface, and C++ with the Windows Driver Kit (WDK) for the virtual driver. Core functionality requires no AI service API keys or Discord account.

- [Development plan and acceptance criteria (Japanese)](docs/development-plan.md)
- [Tasks and assignments (Issues, Japanese)](https://github.com/harmowood/hw-sound-mix-transfer/issues)
- [Instructions for AI agents (Japanese)](AGENTS.md)

## License

The [Microsoft Public License (MS-PL)](driver/virtual-mic/LICENSE) covers all of `driver/virtual-mic/`, including Microsoft’s simpleaudiosample, our C++ components, and their tests. See the [source and change history](driver/virtual-mic/ORIGIN.md). Original code outside this directory is under the [MIT License](LICENSE).
