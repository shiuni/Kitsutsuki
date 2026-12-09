# Kitsutsuki

A tiny auto clicker and key repeater for Windows.

<img width="216" alt="Kitsutsuki" src="docs/screenshot.png" />

## Features

Kitsutsuki repeats a mouse button or key at 1 to 500 presses per second, either while a trigger key is held or toggled on and off with it. The interval can be randomized by a set number of milliseconds without changing the average speed, and BackSpace + Esc stops it from anywhere.

## Getting Started

1. Download the zip from the [latest release](https://github.com/shiuni/Kitsutsuki/releases/latest) and run `Kitsutsuki.exe`.
2. Set the speed (CPS) and the jitter (ブレ) by dragging the number sideways, scrolling over it, or clicking it and typing.
3. Click 起動 and press the trigger key, then click 連打 and press the key or mouse button to repeat.
4. Pick トグル (toggle) or ホールド (hold), press 開始, and use the trigger key.

Turn Raw off if the target application ignores the input. To build from source, run `build.bat`.

## Requirements

- Windows 10 or 11 (64-bit)
- .NET Framework 4.x, which is included with Windows

## License

[Apache License 2.0](LICENSE)
