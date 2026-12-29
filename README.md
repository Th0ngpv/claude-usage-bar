# Claude Usage Bar

See your Claude usage limits at a glance, in the empty left corner of the Windows 11 taskbar.

![The bar on the taskbar, showing 5-hour and 7-day usage, with a card above it graphing each limit by project and its forecast](docs/screenshot.png)

*Shown with sample data.*

- **Two bars:** your 5-hour session and your 7-day limit. A bar turns red at 90%.
- **Forecast:** see whether you'll run out before the reset at your current pace, and roughly when.
- **Graphs:** see how your usage built up over the session and the week, and which projects used the most.
- **Cost estimate:** see how many tokens you've used and what they would cost through the API.
- **Reset notification:** hear when a limit you hit has reset, and which chats are waiting to continue.
- **Blends in:** transparent background, and it follows Windows light and dark mode.
- **Small:** one exe under 100 KB, built from one C# file, with nothing else to install.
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
| Point at a graph | Shows the usage at that time, and the project using the most |
| Click | Refreshes now (it also refreshes every 3 minutes) |
| Right-click | Refresh, turn projects, API cost or notifications on and off, Start with Windows, Quit |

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
- **Thin line:** an estimate for times the bar wasn't running, shaped by Claude Code's logs on your PC.
- **Dashed line:** the forecast. It turns red if you'd run out early.
- **Colors:** your top three projects. Everything else is "Other".

The numbers beside the project names add up to the limit's total. With 64% used, "webshop 36%" means that project used 36 of those 64 points.

A project is the folder you opened Claude Code in. The split is an estimate: Claude Code only reports one total, so the bar shares each rise out by the tokens every project used at the time, weighted by API prices (output costs more than re-reading a cached conversation, for example). Usage from claude.ai, your phone or another computer can't be split, so it counts as "Other", or goes to a project you were using at the same moment.

To hide project names, for example while sharing your screen, right-click and turn off **Show projects**.

## Cost estimate

A line such as "≈ $4.26 at API prices · 10M tokens" shows what Claude Code has used on this PC since that limit started.

**It isn't a bill.** With a Claude subscription you pay your plan's price, whatever this number says. It shows what the same work would cost through the Claude API.

- Prices are Anthropic's API list prices from December 2026, built into the bar. If they change, the estimate is off until the bar is updated.
- Tokens include re-reading the conversation on every reply. That is most of the count, but it is cheap, so tokens and cost don't rise together.
- Web search fees, and usage from claude.ai or other computers, aren't included.

To hide it, right-click and turn off **Show API cost**.

## When a limit resets

If you use up a limit, or a Claude Code chat is stopped by one, you get a Windows notification about a minute after it resets. It names the chats that are waiting for you, and so does the details card. The bar never continues a chat itself.

Claude Code can do that in the terminal: see **Continue automatically at usage limit** in its `/config`.

## Your data

Everything stays on your PC. The bar reads token counts, times and folder names from Claude Code's logs in `%USERPROFILE%\.claude\projects`. Those files also hold your conversations, but the bar doesn't use, store or send that text. It saves usage percentages for about 8 days, and your menu choices, in `%LOCALAPPDATA%\ClaudeUsageBar`.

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
