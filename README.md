# Dynamic Wind & Solar

A Cities: Skylines II mod by **Goaulds**. Wind changes, turbines respond, and clouds matter. Weather decides how much power your wind and solar plants make.

![Dynamic Wind & Solar](Properties/Screenshots/06-cover.jpg)

**Found a bug?** Use the [GitHub form](https://github.com/Goaulds/DynamicWindSolar/issues/new?template=bug_report.yml).

## New in 1.4

**Version 1.4.1** (31 December 2026) · Made for game version 1.7

**See the wind before you build.** Open **Wind map** in Info Views. Moving streaks show where the wind blows. Their color and length show its speed, and purple marks show turbine shadows. Wind can bend around hills and mountains. Choose 32, 75 or 145 m. When you place a turbine, the map opens at rotor height by default.

**Know how much power you have.** **Electricity availability** shows how much power your city makes and uses. **Electricity trade** shows actual imports and exports. The 24-hour chart shows coming weather, wind and solar output, and how long batteries may cover demand.

**See where power and money go.** Check how much power goes to waste when a line or an export link hits its limit. **Result now** shows what your wind and solar power earns after upkeep.

**Get a heads-up.** Smart warnings can flag long calm periods, cloudy days that may leave batteries partly charged, heavy battery use, low charge or a likely shortage. Use the bell to turn them on or off.

Click the wind icon in the top-left corner to open the forecast. Use **Show wind map while placing turbines** in Options to control when the map opens automatically.

## Solar upgrades from 1.3

Charged solar plant batteries can supply power after sunset. This is on by default and has its own switch.

![Solar batteries at night: base game and with the mod](Properties/Screenshots/01-night-battery.jpg)

- **Solar plant details**: see status, sun height, cloud and snow losses, output, and running costs. Preview the 24-hour average and maximum output before you build.
- **Advanced Tracking System**: shifts some output from noon to morning and late afternoon. The total stays about the same over a clear day.
- **Solar Tracker**: a ¢5,000 upgrade for turbines with Solar Assist. It adds about 25% more solar energy over a clear day.
- **Snow on panels**: reduces output until the snow melts or slides off. Tracked panels clear about twice as fast.
- **Time & Weather Anarchy**: solar output follows the game's daylight, clouds, temperature and snow, including changes made through Time & Weather Anarchy.

## IMPORTANT for existing cities

- **Updating to 1.4**: terrain and softer wind shadows can make a turbine produce more or less power. Check Wind map at rotor height and select the turbine to see its local wind.
- **Updating from before 1.3**: snow and sun tracking change solar output. You can turn off "Snow on solar panels" and "Sun tracking" in Options > Clouds and solar.
- **Coming from a version before 1.2**: turbines standing behind each other now get less wind. Existing cities with multiple turbines can show a one-time notice. You can turn off Wind shadow.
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
- **Forecast uncertainty**: the weather forecast updates every three game hours. Set **Forecast uncertainty** to 0% to remove the extra uncertainty added by the mod. Output can still change with clouds and city conditions.
- **Battery outlook**: the daily charge readout and charge line use active batteries and leave out the Emergency Battery Station. The run-out time is when the first battery is expected to run empty and power from the batteries drops.
- **Turbine details**: status, local wind, output and power curve

Natural disasters stay as in the base game. Turbines do not react to tornadoes.

![Forecast of calm wind and battery charge](Properties/Screenshots/14-forecast-calm.jpg)

![Wind shadow: the same turbines without and with the mod](Properties/Screenshots/07-wind-shadow.jpg)

## Tips for placing turbines
- **Compare the 24 h average**, not only the maximum. A spot without wind shadow is not always the best one.
- **Place rows across the usual wind** and leave space. Use the purple shadows on the map to check which turbines sit behind others.
- **Do not put everything on the hilltop.** Turbines on slopes and in valleys can keep running after hilltop turbines stop.
- **Bigger is not always better.** In very strong wind a small turbine can make more power than a big one, because it stands lower.
- **Mix sizes.** Small turbines barely affect tall ones, so they can fill the gaps.
- **Strong wind hides wind shadow.** It matters most in light and medium wind.
- **Add solar panels to turbines.** They keep working in calm weather and in storms.

![The same turbine on a hilltop, on a slope and on flat land](Properties/Screenshots/08-places.jpg)

## Running costs

In the default **Balanced** mode, wind and solar upkeep follows output, from 30% at zero output to 100% at full power. Fixed upgrade costs can keep the total above 30% when a turbine stands still. Choose **Base game** or **Custom** under Options > Dynamic Wind & Solar > Costs.

**Result now** estimates the value of power sold in the city and exported, minus upkeep. Open **Details** for **Money by model**, the turbine list and wind readings by height. The money estimate includes upkeep for switched-off plants and uses the service budget to estimate wages. District cost changes are left out.

## Click a turbine to see its data

Select any wind turbine to see its status, the wind at its height, its output, its storm limits and its full power curve.

![Turbine panels: running on the left, stopped by storm protection on the right](docs/img/turbine-panels.png)

*Left: running at full power. Right: stopped by a storm, waiting for the wind to ease. Cut-out was set to 150% here; the default is 200%.*

A full illustrated guide is in [`docs/index.html`](docs/index.html). Download the repository to open it in a browser.

## Saves, removal and performance

You can add the mod to an existing city. Make a backup before removing it. Purchased Solar Trackers are lost when you load and save without the mod.

Placement help can affect frame rate while you hold a turbine.

## Found a bug? Send it here

- 💬 **[Goaulds Mods on Discord](https://discord.gg/vzjnrNJtKc)** for questions, bugs and ideas
- 🐙 **[Bug report form on GitHub](https://github.com/Goaulds/DynamicWindSolar/issues/new?template=bug_report.yml)** (free account required, reports are public)

How to make a report:

1. In the game, open **Options > Dynamic Wind & Solar > Support** and click **Create bug report**. The folder with the report file opens.
2. Read the file. It can contain names of custom assets and mods.
3. Click **Report on GitHub**.
4. Describe what happened and attach the report file.

The mod uploads nothing by itself.

## Source code

The source is public so that you can read how the mod works. It is **not open source**: copying, changing or reusing it needs written permission from Goaulds. See [LICENSE](LICENSE).

`UI/types` is not included, because those files come from the game's official UI mod template.

Seasonal wind data: NASA POWER. The mod icon and the illustrations in the guide were made with AI. Screenshots are from the game.

## Support

If you like the mod, a like helps other players find it.

The mod is free and will stay free. You can support my work on [Ko-fi](https://ko-fi.com/goaulds).

## Feedback and suggestions

Share ideas and questions in the [Paradox forum thread](https://forum.paradoxplaza.com/forum/threads/dynamic-wind-solar-feedback-and-suggestions.1958767/).
