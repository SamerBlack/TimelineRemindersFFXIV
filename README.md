# Timeline Reminders

A Dalamud plugin for FINAL FANTASY XIV that lets you plan your mitigation on a timeline and reminds you on screen when it's time to press each button.

## Features

* **Plans per fight and job**: each preset is tied to a duty and a job, so only the mitigation your job can use is offered.
* **Visual timeline**: one row per mitigation ability (sorted by cooldown, drag rows to reorder), reminders as blocks you can add, drag and edit. A Play button previews the plan through the real overlay without being in combat.
* **Reminders your way**: warning (countdown before) and linger (time after), custom text and color, countdown on/off, game sound effects, and a glow when it's time to press.
* **Game rules built in**: cooldowns and charges (including shared cooldowns), the right ability rank for your level and level sync.
* **Phases**: fights split into phases, each started by a trigger (an enemy appears, becomes targetable/untargetable, starts a cast, or drops below an HP %). View all phases side by side or one at a time.
* **Fight recorder**: optionally record enemy appearances, casts and HP during pulls, then pick phase triggers from what actually happened.
* **FFLogs import**: with your own free FFLogs API key, import phase names and lengths, suggested triggers and boss abilities (raidwides, tankbusters) from a log link, and line your mitigation up with them.

## Installing

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this link, tick **Enabled**, and click Save:
   `https://raw.githubusercontent.com/SamerBlack/TimelineRemindersFFXIV/master/repo.json`
3. Type `/xlplugins`, search for **Timeline Reminders**, and install it.

## Commands

* `/tr` opens the main window.
* `/tr start` and `/tr stop` start and stop a test timer.
* `/tr phase 2` jumps to phase 2, `/tr next` to the next phase.

## Building

1. Install XIVLauncher and run the game with Dalamud at least once.
2. Open `TimelineReminders.slnx` in Visual Studio or Rider and build.
3. The plugin is built to `TimelineReminders/bin/x64/Debug/TimelineReminders.dll`.

## Loading it in game

1. `/xlsettings` → Experimental → add the full path to `TimelineReminders.dll` to Dev Plugin Locations.
2. `/xlplugins` → Dev Tools → Installed Dev Plugins → enable Timeline Reminders.

## Development

Built from the Dalamud [SamplePlugin](https://github.com/goatcorp/SamplePlugin) template, with substantial help from an AI coding assistant (Claude). If you submit this to the official Dalamud repository, review their [AI Usage Policy](https://dalamud.dev/plugin-publishing/ai-policy) and disclose AI use as it requires.
