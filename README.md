# Dynamic Wind & Solar

A Cities: Skylines II mod by **Goaulds**. Wind changes, turbines respond, and clouds matter. Weather decides how much power your wind and solar plants make.

![Dynamic Wind & Solar](Properties/Screenshots/06-cover.jpg)

**Found a bug?** Write to [Goaulds.Mod@gmail.com](mailto:Goaulds.Mod@gmail.com) or use the [GitHub form](https://github.com/Goaulds/DynamicWindSolar/issues/new?template=bug_report.yml)

## New in 1.3: your solar batteries finally work at night

In the base game (1.7.0f1), the battery in a solar plant stops working at night. Your city buys power from the neighbors while the battery still has charge. This mod fixes it.

![Solar batteries at night: base game and with the mod](Properties/Screenshots/01-night-battery.jpg)

- **Solar plant details**: status, sun height, clouds, snow, 24-hour average and maximum, before and after you build
- **Follow the sun**: the Advanced Tracking System gives more power in the morning and late afternoon, and less at noon
- **Solar Tracker**: a new ¢3,000 upgrade for turbines with Solar Assist, about 25% more solar energy over a clear day
- **Snow on panels** lowers solar output until it melts or slides off
- **Works with Time & Weather Anarchy**: its time of day, clouds, temperature and snow change your solar output

## IMPORTANT for existing cities

- **Solar output changes with 1.3**: snow and sun tracking affect it. You can turn off "Snow on solar panels" and "Sun tracking" in Options > Clouds and solar.
- **Coming from a version before 1.2**: turbines standing behind each other now get less wind. The game shows a message once, and you can turn off Wind shadow.
- **If you remove the mod**: your turbines stay, but purchased Solar Trackers disappear. Wind, power output and upkeep return to the base game, so upkeep can go up.

## Install

- **Recommended: [Paradox Mods](https://mods.paradoxplaza.com/mods/175086/Windows)**. It installs from inside the game and updates by itself.
- **Manual: [download the ZIP](https://github.com/Goaulds/DynamicWindSolar/releases/latest)**, close the game, and extract the `DynamicWindSolar` folder into
  `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`

Use only one of the two. A manual install does not update by itself. Support is for the current official version of the game.

## What it does

- **Dynamic and seasonal wind** based on the map's prevailing wind and monthly climate averages
- **Wind shadow**: turbines take wind from those behind them, by wind direction and real rotor height
- **Placement help**: wind shadow and expected output for the next 24 hours while you place a turbine
- **Local gusts, small differences and noise** that follow the wind
- **Turbine height**: taller models reach full power at lower map wind speeds
- **Storm protection**: each turbine throttles, stops and restarts by its own local wind
- **Clouds, daylight and snow** change solar output
- **Batteries work without sun or wind**, as an option that is on by default
- **24-hour forecast** that is revised every three game hours and is less certain further ahead
- **Turbine details**: status, local wind, output and power curve

Natural disasters stay as in the base game. Turbines do not react to tornadoes.

![Forecast of a storm shutdown](Properties/Screenshots/02-forecast.jpg)

![Wind shadow: the same turbines without and with the mod](Properties/Screenshots/07-wind-shadow.jpg)

## Tips for placing turbines
- **Compare the 24 h average**, not only the maximum. A spot without wind shadow is not always the best one.
- **Place rows across the usual wind** and leave space. In our test the front turbine made 3.7 MW, and the last one behind it only 2.1 MW.
- **Do not put everything on the hilltop.** In our storm test the hilltop turbine stopped, while the ones on the slope and in the valley ran at full power.
- **Bigger is not always better.** In very strong wind a small turbine can make more power than a big one, because it stands lower.
- **Mix sizes.** Small turbines barely affect tall ones, so they can fill the gaps.
- **Strong wind hides wind shadow.** It matters most in light and medium wind.
- **Add solar panels to turbines.** They keep working in calm weather and in storms.

![The same turbine on a hilltop, on a slope and on flat land](Properties/Screenshots/08-places.jpg)

## Running costs

In the base game a turbine costs the same whether it runs or stands still. By default, upkeep now follows output: 30% in calm weather, 100% at full power, and never more than the base game price. Choose **Base game** or **Custom** under Options > Dynamic Wind & Solar > Costs. The **Money** part of the forecast panel shows upkeep, export value and balance.

## Click a turbine to see its data

Select any wind turbine to see its status, the wind at its height, its output, its storm limits and its full power curve.

![Turbine panels: running on the left, stopped by storm protection on the right](docs/img/turbine-panels.png)

*Left: running at full power. Right: stopped by a storm, waiting for the wind to ease. Cut-out was set to 150% here; the default is 200%.*

A full illustrated guide is in [`docs/index.html`](docs/index.html). Download the repository to open it in a browser.

## Tested: saves, removal and performance

The table and the performance numbers below were measured with version 1.0.

Tested in a city with about 130,000 residents, 40 wind turbines and a solar plant.

**You can add or remove the mod at any time.** Since 1.3, a purchased Solar Tracker is stored in the save. Tested with 1.3: a city with it loaded, ran and saved without the mod. The tracker was gone, with no visible leftovers. Make a backup save before you remove any mod.

| Test | Result |
|---|---|
| City saved in the middle of a storm, then loaded **without** the mod | Loaded without errors. Turbines and power were back to normal within about a minute |
| The same save loaded **with** the mod again | Storm protection was active right after loading |
| Full storm: 40 turbines, wind up to 83 km/h, cut-out set to 150% | The forecast said up to 31 would stop, and 31 stopped. Wind power fell from 293 MW to 18 MW. All 31 restarted in groups as the wind eased |

**Performance** in the same city, with detailed logging on:

| Measured | Value |
|---|---|
| Low graphics, VSync off, top game speed, without the mod | about 130 fps |
| Same settings with the mod | 139 to 140 fps, so no measurable drop |
| High graphics, with and without the mod | 31 to 32 fps both times |
| Opening the forecast panel | no visible change in frame rate |
| Turbine update, about twice a second at high game speed | under 1 ms on average, rare peaks up to 12 ms |
| Forecast refresh | about 2 to 3 ms on average, one peak of 15 ms |

These numbers come from one PC and one city. As with any mod, keep a backup of cities you care about.

## Found a bug? Send it here

- 📧 **Email: [Goaulds.Mod@gmail.com](mailto:Goaulds.Mod@gmail.com)** (no GitHub account needed)
- 🐙 **[Bug report form on GitHub](https://github.com/Goaulds/DynamicWindSolar/issues/new?template=bug_report.yml)** (free account required, reports are public)

How to make a report:

1. In the game, open **Options > Dynamic Wind & Solar > Support** and click **Create bug report**. The folder with the report file opens.
2. Read the file. It can contain names of custom assets and mods.
3. Click **Send report by email** or **Report on GitHub**.
4. Describe what happened and attach the report file.

The mod uploads nothing by itself.

## Source code

The source is public so that you can read how the mod works. It is **not open source**: copying, changing or reusing it needs written permission from Goaulds. See [LICENSE](LICENSE).

`UI/types` is not included, because those files come from the game's official UI mod template.

Seasonal wind data: NASA POWER. The mod icon and the illustrations in the guide were made with AI. Screenshots are from the game.

## Support

The mod is free and will stay free. You can support my work on [Ko-fi](https://ko-fi.com/goaulds).

## Feedback and suggestions

Share ideas and questions in the [Paradox forum thread](https://forum.paradoxplaza.com/forum/threads/dynamic-wind-solar-feedback-and-suggestions.1958767/).
