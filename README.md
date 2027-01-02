# Dynamic Wind & Solar

A Cities: Skylines II mod by **Goaulds**. Wind changes, turbines respond, and clouds matter. Weather decides how much power your wind and solar plants make.

![Dynamic Wind & Solar](Properties/Screenshots/01-forecast.jpg)

**Found a bug?** Email **Goaulds.Mod@gmail.com**.

## New in 1.5.0

Made for game version 1.7.

**Play with Balanced wind.** The new default generally gives less wind power than 1.4.1, with shorter calm spells. Go to **Options > Dynamic Wind & Solar > Gameplay > Wind** and use **Wind balance** to choose **Gentle** for less wind, **Strong** for more, or **Classic** for the 1.4.1 wind model.

**Build toward windy hills.** Open **Wind map** in Info Views and switch to **Average** to see expected yearly output. Look for orange areas on hills and other exposed land, then plan where to expand and build your wind farm. Switch to **Now** for live wind speed and direction. Moving streaks show the wind, and purple marks show turbine shadows. Choose 32, 75 or 145 m. When you place a turbine, the map opens at rotor height by default.

**Know how much power you have.** The forecast window shows current production and demand under **Electricity availability** and actual imports and exports under **Electricity trade**. The 24-hour chart shows wind and solar output, battery charge and **City use**. The demand line follows expected changes with temperature and uses current demand where an estimate is unavailable.

**See where power and money go.** Check how much power goes to waste when a line or an export link hits its limit. **Wind & solar result** estimates what your wind and solar power earns after running costs. Open **Details** for **Price now** and the separate **City imports** line.

**Get a heads-up.** Smart warnings can flag long calm periods, cloudy days that may leave batteries partly charged, heavy battery use, low charge or a likely shortage. Use the bell to turn them on or off.

Click the wind icon in the top-left corner to open the forecast. Use **Show wind map while placing turbines** in Options to control when the map opens automatically. In the mod's Options, use **Help > News > Show what's new** to reopen the release card.

The **Wind power** and **Solar power** bars end at the capacity your switched-on, grid-connected plants have after budget and staffing effects. Weather changes the current output against that limit. The wind bar's **Usual** marker applies each eligible turbine's yearly output share to its available capacity. The yearly estimate accounts for storm shutdowns and uses the installed farm layout for wind shadows, so switching only changes which turbine outputs count. **Details** still shows rated power.

## Solar upgrades from 1.3

Charged solar plant batteries can supply power after sunset. This is on by default and has its own switch.

![Forecast of when the battery runs out](Properties/Screenshots/03-battery.jpg)

- **Solar plant details**: see status, sun height, cloud and snow losses, output, and running costs. Preview the 24-hour average and maximum output before you build.
- **Advanced Tracking System**: shifts some output from noon to morning and late afternoon. The total stays about the same over a clear day.
- **Solar Tracker**: a ¢5,000 upgrade for turbines with Solar Assist. It adds about 25% more solar energy over a clear day.
- **Snow on panels**: reduces output until the snow melts or slides off. Tracked panels clear about twice as fast.
- **Time & Weather Anarchy**: solar output follows the game's daylight, clouds, temperature and snow, including changes made through Time & Weather Anarchy.

## IMPORTANT for existing cities

- **Updating to 1.5.0**: check wind output and the forecast after loading. Choose **Classic** under **Wind balance** to use the 1.4.1 wind model.
- **Updating to 1.4**: terrain and softer wind shadows can make a turbine produce more or less power. Check Wind map at rotor height and select the turbine to see its local wind.
- **Updating from before 1.3**: snow and sun tracking change solar output. You can turn off **Snow on solar panels** and **Sun tracking** in the mod's Options under **Gameplay > Solar**.
- **Coming from a version before 1.2**: turbines standing behind each other now get less wind. Existing cities with multiple turbines can show a one-time notice. You can turn off Wind shadow.
- **If you remove the mod**: your turbines stay, but purchased Solar Trackers disappear. Wind, power output and upkeep return to the base game, so upkeep can go up.

## Install

- **Recommended: [Paradox Mods](https://mods.paradoxplaza.com/mods/175086/Windows)**. It installs from inside the game and updates by itself.
- **Manual: [download the ZIP](https://github.com/Goaulds/DynamicWindSolar/releases/latest)**, close the game, and extract the `DynamicWindSolar` folder into
  `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`

Use only one of the two. A manual install does not update by itself.

## What it does

- **Dynamic and seasonal wind** based on the map's prevailing wind and monthly climate averages
- **Wind shadow**: turbines take wind from those behind them, by wind direction and real rotor height
- **Placement help**: see the site rating, expected yearly output, current and usual wind shadow losses, and expected output for the next 24 hours
- **Local gusts, small differences and noise** that follow the wind
- **Turbine height**: taller models reach full power at lower map wind speeds
- **Storm protection**: each turbine throttles, stops and restarts by its own local wind. Blades turn visibly in light winds, spin faster before a shutdown and restart gradually.
- **Clouds, daylight and snow** change solar output
- **Batteries work without sun or wind**, as an option that is on by default
- **Forecast uncertainty**: the weather forecast updates every three game hours. Set **Forecast uncertainty** to 0% to remove the extra uncertainty added by the mod. Output can still change with clouds and city conditions.
- **Battery outlook**: the daily charge readout and charge line use active batteries and leave out the Emergency Battery Station. The run-out time is when the first battery is expected to run empty and power from the batteries drops.
- **Turbine details**: status, local wind, output and power curve

Natural disasters stay as in the base game. Turbines do not react to tornadoes.

![Forecast of strong wind and battery charge](Properties/Screenshots/04-strong-wind.jpg)

![Live wind map with the purple wind shadow](Properties/Screenshots/05-wind-map.jpg)

## Tips for placing turbines
- **Compare the 24 h average and yearly output** when choosing between sites.
- **Place rows across the usual wind** and leave space. Use the purple shadows on the map to check which turbines sit behind others.
- **Do not put everything on the hilltop.** Turbines on slopes and in valleys can keep running after hilltop turbines stop.
- **Bigger is not always better.** In very strong wind a small turbine can make more power than a big one, because it stands lower.
- **Mix sizes.** Small turbines barely affect tall ones, so they can fill the gaps.
- **Strong wind hides wind shadow.** It matters most in light and medium wind.
- **Add solar panels to turbines.** They keep working in calm weather and in storms.

![Site rating and yearly output before you build](Properties/Screenshots/07-placement.jpg)

## Wind or sun? Know your map

These are simulated averages as a share of rated power. Wind uses **Balanced** and the 145 m Wind Turbine. **Flat land** and **Windy spot** are yearly wind averages, and the four wind seasons are for the windy spot. Solar averages count daylight hours only and leave out snow. Output varies by site.

| Map | Wind: flat land | Wind: windy spot | Wind: winter | Wind: spring | Wind: summer | Wind: autumn | Sun by day: year | Sun by day: winter | Sun by day: spring | Sun by day: summer | Sun by day: autumn |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Mountain Village | 34% | 58% | 74% | 58% | 45% | 55% | 34% | 18% | 38% | 44% | 28% |
| Waterway Pass | 44% | 55% | 49% | 68% | 52% | 53% | 41% | 25% | 44% | 51% | 38% |
| Archipelago Haven | 43% | 55% | 64% | 48% | 55% | 51% | 40% | 21% | 41% | 56% | 35% |
| Sweeping Plains | 38% | 54% | 52% | 57% | 55% | 52% | 38% | 25% | 42% | 46% | 33% |
| Great Highlands | 44% | 52% | 68% | 49% | 34% | 58% | 29% | 10% | 35% | 38% | 21% |
| Twin Mountain | 32% | 49% | 71% | 51% | 22% | 54% | 24% | 4% | 28% | 33% | 14% |
| Corral Riches | 47% | 49% | 51% | 57% | 40% | 47% | 46% | 31% | 50% | 55% | 43% |
| Sunshine Peninsula | 40% | 47% | 57% | 47% | 36% | 47% | 57% | 56% | 58% | 56% | 58% |
| River Delta | 24% | 46% | 46% | 49% | 43% | 44% | 42% | 33% | 46% | 47% | 40% |
| Barrier Island | 26% | 43% | 42% | 44% | 45% | 41% | 46% | 39% | 52% | 49% | 42% |
| Windy Fjords | 30% | 42% | 32% | 45% | 52% | 37% | 33% | 17% | 38% | 42% | 26% |
| Lakeland | 22% | 31% | 37% | 33% | 24% | 30% | 26% | 5% | 30% | 35% | 15% |

## Running costs

With **Running costs** set to **Balanced** by default, wind and solar upkeep follows output, from 30% at zero output to 100% at full power. Fixed upgrade costs can keep the total above 30% when a turbine stands still. Choose **Base game** or **Custom** under **Options > Dynamic Wind & Solar > Gameplay > Costs**.

**Wind & solar result** estimates the value of billable wind and solar power sold in the city plus wind and solar export revenue, minus upkeep and wages. Open **Details** for **Money by model**, **City imports**, the **Turbine list** and wind readings by height. The turbine list has **Now / max (MW)**, **24 h range (MW)** and **Status** columns. The money estimate includes upkeep for switched-off plants and uses the service budget to estimate wages. District cost changes are left out.

**Price now**, at the top of **Details**, shows the current sell price, buy price and city service fee in ¢ per MWh. The forecast reads them when you open it and on each refresh. Valid prices are shown at zero flow, even in an empty city. A dash means the price is unknown. The price rows show whole numbers, while the monthly money estimates use the same readings at full precision.

## Click a turbine to see its data

Select a wind turbine to see its **Wind** readings, yearly average and site rating. Turbines with panels show separate **Wind** and **Solar** efficiency. At night, the solar summary shows the status, 0% efficiency and the 24 h average. **Electricity production** shows the combined output.

Open **Details** at the bottom for storm limits, turbine height, noise, running cost, extra solar readings and the power curve with its live **Now** row. Details starts closed for each selection.

## Saves, removal and performance

You can add the mod to an existing city. Make a backup before removing it. Purchased Solar Trackers are lost when you load and save without the mod.

Placement help can affect frame rate while you hold a turbine.

## Found a bug? Send it here

1. In the game, open **Options > Dynamic Wind & Solar > Help > Bug reports** and click **Create bug report**. The folder with the report file opens.
2. Read the file. It can contain names of custom assets and mods.
3. Describe what happened and email the report file to **Goaulds.Mod@gmail.com**.

The mod uploads nothing by itself.

## Source code

The source is available to read. Copying, changing or reusing it needs written permission from Goaulds. See [LICENSE](LICENSE).

Seasonal wind data: NASA POWER. The mod icon and the illustrations in the guide were made with AI. Screenshots are from the game.

## Support

If you like the mod, a like helps other players find it.

The mod is free. You can support it on [Ko-fi](https://ko-fi.com/goaulds).

## Feedback and suggestions

Share ideas and questions in the [Paradox forum thread](https://forum.paradoxplaza.com/forum/threads/dynamic-wind-solar-feedback-and-suggestions.1958767/).
