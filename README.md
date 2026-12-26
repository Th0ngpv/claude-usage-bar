# Claude Usage Bar

See your Claude usage limits at a glance, in the empty left corner of the Windows 11 taskbar.

![The bar on the taskbar, showing 5-hour and 7-day usage, with a card above it graphing each limit and its forecast](docs/screenshot.png)

*Shown with sample data.*

- **Two bars:** your 5-hour session and your 7-day limit. A bar turns red at 90%.
- **Forecast:** see whether you'll run out before the reset at your current pace, and roughly when.
- **Graphs:** see how your usage built up over the session and the week.
- **Blends in:** transparent background, and it follows Windows light and dark mode.
- **Small:** one exe under 50 KB, built from one C# file, with nothing else to install.
- **No token cost:** it reads usage from Claude Code's own `/usage` command.

## Requirements

- Windows 11 with a centered taskbar (the default)
- [Claude Code](https://code.claude.com/docs), signed in with a Claude subscription. Either the VS Code extension or the native install (`claude.exe`) works.

## Install

1. Download `ClaudeUsageBar.exe` from the [latest release](https://github.com/Th0ngpv/claude-usage-bar/releases/latest).
2. Put it in a folder where it can stay, then run it.
3. Right-click the bar and choose **Start with Windows**.

The exe isn't code-signed, so Windows SmartScreen may warn you the first time. You can check the download against the `.sha256` file in the release, or [build it yourself](#build-from-source).

## Use

| Action | Result |
| --- | --- |
| Hover | Shows a graph of every limit, when it resets and the forecast |
| Point at a graph | Shows the usage at that time |
| Click | Refreshes now (it also refreshes every 3 minutes) |
| Right-click | Refresh, Start with Windows, Quit |

The bar hides while a fullscreen app is in front.

To uninstall, turn off **Start with Windows**, quit the bar, then delete the exe and the `%LOCALAPPDATA%\ClaudeUsageBar` folder.

## How it works

Every 3 minutes the bar runs this and reads the percentages from the reply:

```
claude -p "/usage" --output-format json --no-session-persistence --safe-mode
```

The bar makes no network requests of its own, and it never reads your Claude login. Claude Code does the talking, as it does when you type `/usage` yourself.

If a Claude Code version ever treats `/usage` as a real prompt, that check would use some tokens. The bar looks at the reported cost, and stops refreshing automatically if it is above zero.

## Forecast

The faded part of each bar shows where your usage is heading by the reset. If you're on course to run out first, it turns red along with the percentage, and the details card shows roughly when.

- **Session (5h):** uses your pace over the last hour, so it reacts when you speed up or slow down. Until it has 30 minutes of readings, it uses your average since the session started.
- **Week:** uses your average since the week started, so nights and breaks are counted.

It is an estimate that assumes you carry on at the same pace. Claude Code reports whole percentages, so expect it to move around a little. Early in a session (15 minutes) or week (12 hours), it says "Too early to estimate".

## Graphs

Each graph runs from the start of the limit to its reset, with 100% as the dotted line at the top.

- **Solid line:** your recorded usage.
- **Thin line:** no readings, because the bar wasn't running. It just joins the readings on either side.
- **Dashed line:** the forecast. It turns red if you'd run out early.

Claude Code only reports current usage, so graphs fill in from when you first run the bar. Readings are kept for about 8 days in `%LOCALAPPDATA%\ClaudeUsageBar\history.csv`, and the bar doesn't send them anywhere.

## Troubleshooting

| Problem | Fix |
| --- | --- |
| The bar is dimmed | The last refresh failed, so the numbers may be old. Hover to see why, and click to retry. |
| "Claude Code not found" | The bar looks in the VS Code extensions folder, then `%USERPROFILE%\.local\bin`, then `PATH`, for `claude.exe`. An npm install that only provides `claude.cmd` isn't detected. |
| It covers the Start button | Your taskbar is left-aligned. Set it to center in Settings > Personalization > Taskbar. |
| It overlaps the weather | Turn off **Widgets** in the same settings page. |
| It stopped starting with Windows | If you moved the exe, turn **Start with Windows** on again from the new location. |

The bar shows on the main display only.

## Build from source

Windows already includes the compiler, so you don't need an SDK:

```
.\build.cmd
```

Quit the bar first if it is running from the same folder. All the code is in [ClaudeUsageBar.cs](ClaudeUsageBar.cs).

To publish a release, update the version in `ClaudeUsageBar.cs`, add notes to [CHANGELOG.md](CHANGELOG.md), then push a tag such as `v1.0.1`. GitHub Actions builds the exe and creates the release.

## License

[MIT](LICENSE)

This is an unofficial project. It is not affiliated with or endorsed by Anthropic. Claude is a trademark of Anthropic.
