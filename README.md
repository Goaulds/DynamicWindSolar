# Dynamic Wind & Solar

A Cities: Skylines II mod by **Goaulds**. Wind changes, turbines respond, and clouds matter. Weather decides how much power your wind and solar plants make.

![A storm front reaches a wind farm](Properties/Screenshots/1-storm-arrives.jpg)

**Found a bug?** [Send a bug report](https://github.com/Goaulds/DynamicWindSolar/issues/new?template=bug_report.yml)

## What it does

- **Dynamic and seasonal wind** based on the map's prevailing wind and monthly climate averages
- **Turbine height**: taller models reach full power at lower map wind speeds
- **Storm protection**: each turbine throttles, stops and restarts by its own local wind
- **Clouds and daylight** change solar output
- **24-hour forecast** that is revised every three game hours and is less certain further ahead
- **Turbine details**: status, local wind, output and power curve

Natural disasters stay as in the base game. Turbines do not react to tornadoes in 1.0.

![Forecast of a storm shutdown](Properties/Screenshots/2-storm-forecast.jpg)

## Click a turbine to see its data

Select any wind turbine to see its status, the wind at its height, its output, its storm limits and its full power curve.

![Turbine panels: running on the left, stopped by storm protection on the right](docs/img/turbine-panels.png)

*Left: running at full power. Right: stopped by a storm, waiting for the wind to ease. Cut-out was set to 150% here; the default is 200%.*

A full illustrated guide is in [`docs/index.html`](docs/index.html). Download the repository to open it in a browser.

## Found a bug? Send it here

**➡️ [Open the bug report form](https://github.com/Goaulds/DynamicWindSolar/issues/new?template=bug_report.yml)** (a free GitHub account is required)

1. In the game, open **Options > Dynamic Wind & Solar > Support** and click **Create bug report**. The folder with the report file opens.
2. Read the file. It can contain names of custom assets and mods.
3. Click **Send bug report** in the same place, or use the link above.
4. Describe what happened and drag the report file onto the form.

Reports on this page are public. The mod uploads nothing by itself.

## Source code

The source is public so that you can read how the mod works. It is **not open source**: copying, changing or reusing it needs written permission from Goaulds. See [LICENSE](LICENSE).

`UI/types` is not included, because those files come from the game's official UI mod template.

Seasonal wind data: NASA POWER. The mod icon and the illustrations in the guide were made with AI. Screenshots are from the game.

## Support

The mod is free and will stay free. You can support my work on [Ko-fi](https://ko-fi.com/goaulds).
