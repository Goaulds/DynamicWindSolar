# Changelog

## 1.5.0

### New

- **Wind balance** defaults to **Balanced**, with generally less wind power and shorter calm spells than in 1.4.1. Choose **Gentle** for less wind, **Strong** for more, or **Classic** for the 1.4.1 wind model.
- The **Wind map** has **Now** for live wind and **Average** for expected yearly output. Wind streaks are clearer, and purple shadows turn with the wind.
- Turbine panels and placement previews show expected yearly output and a site rating. Placement shows current and usual wind shadow losses.
- The 24-hour chart has a **City use** line that shows how demand is expected to change with temperature. It uses current demand where an estimate is unavailable.
- **Price now** at the top of forecast **Details** shows the current sell price, buy price and city service fee in ¢ per MWh.

### Changed

- Options are grouped into **Gameplay**, **Forecast**, **Advanced** and **Help**. You can reopen **What's new** from **Help > News**. Readings follow the game's unit and clock settings.
- The forecast labels the renewable balance **Wind & solar result** and shows **City imports** separately.
- Trade prices and costs update together. Missing prices and unavailable sales show a dash, and negative prices and service fees count in the totals.
- The forecast's wind and solar bars use available capacity after budget and staffing effects. The wind bar's **Usual** marker uses the same switched-on, connected turbines. Weather losses use available capacity.
- Wind turbine rotors now follow wind speed. They turn visibly in weak winds, spin much faster before a storm shutdown, and restart gradually.
- The turbine panel shows separate **Wind** and **Solar** efficiency, with **Solar** shown when panels are fitted. **Details** starts closed and contains storm limits, costs, extra solar readings and the power curve with a live **Now** row.
- Turbines show **Wind shadow** when nearby turbines are the main cause of lost output. The solar summary shows 0% efficiency at night, cloud cover during the day and snow loss when present.
- The battery forecast warns when the first battery may run out and reduce supply, even if others still have charge. A battery can warn again after it charges.

### Fixed

- Paused money figures use measured production and leave out the small amount of power reserved for storm-stopped turbines' batteries.
- **Classic** uses the 1.4.1 seasonal coordinates, paused wind readings and overnight shortage rules.
- The new wind modes retry missing map wind measurements. The wind balance notice can still appear if you leave a city before seeing it.
- Stopped turbines show 0% wind efficiency, and switched-off turbines stay out of storm counts. Disconnected turbines show their status and disconnected solar panels forecast zero output.
- Running cost changes update while the game is paused. Negative half amounts round the same way in the money and trade displays.
- The Wind map can recover on the next city load after a registration error.

## 1.4.1 (2026-12-31)

### New

- The forecast window has an Add-ons section. It shows Battery Pack as Installed or gives a link to get it. You can hide the section in Options.

### Changed

- New Solar Trackers cost ¢5,000 instead of ¢3,000 and still have no upkeep. Trackers you already own do not change.

### Fixed

- The Solar Tracker could be bought without Solar Assist, where it did nothing. It is now locked until the selected turbine has Solar Assist.

## 1.4.0 (2026-12-30)

### New

- A live Wind map in Info Views shows wind speed, direction and turbine shadows at three heights. It opens at rotor height during placement by default.
- The forecast shows Electricity availability and Electricity trade, with separate wind, solar and battery bars and reasons for changes.
- The 24-hour chart shows wind and solar output and predicted battery charge. The forecast estimates when batteries will run empty and whether imports or a shortage may follow.
- The trade section shows wasted MW and identifies a grid bottleneck or a full export link when it can.
- Smart warnings flag calm periods, poor battery charging, heavy battery use, low charge and likely shortages. The forecast window has a bell switch.

### Improved

- Wind follows a main direction across the map and bends with the terrain. Turbine shadows start more softly.
- Result now estimates the balance using actual city sales and exports. Money by model splits wind and solar output and costs for turbines with panels.
- Forecast demand follows the game's temperature effect when the data is available. The battery charge line uses active batteries and leaves out the Emergency Battery Station.
- Weather messages use simpler words and hide brief changes. Battery warnings combine related messages and change less often near empty.

### Fixed

- Plants without a grid connection stay out of the power forecast.
- The fallback seasonal wind pattern peaks in July on southern maps.

## 1.3.0 (2026-12-29)

- **Night batteries**: charged solar plant batteries can supply power at night. "Batteries work without sun or wind" is on by default.
- **Solar plant panel**: see status, sun height, cloud loss, snow, output, 24 h average and maximum output, and running cost.
- **Solar placement help**: preview 24 h average and maximum output.
- **Advanced Tracking System**: shifts solar plant output from noon to the morning and late afternoon and keeps about the same total over a clear day.
- **Solar Tracker**: a new ¢3,000 turbine upgrade for Solar Assist. It adds about 25% solar energy over a clear day and never lowers solar output.
- **Snow on solar panels**: snow cuts solar output by up to 80% and melts or slides off. Tracked panels clear about twice as fast.
- **Interface**: corrected several texts and moved the wind message beside the wind icon.

**Existing cities**: snow and tracking affect solar output. Turn off "Snow on solar panels" and "Sun tracking" in Options > Clouds and solar to disable both effects.

**Saves**: a purchased Solar Tracker is stored in the city save. Make a backup save before removing the mod.

## 1.2.0 (2026-12-29)

- **IMPORTANT**: dense wind farms may produce less power. You can turn wind shadow off in Options.
- New: wind shadow between turbines, with a strength setting
- New: placement help with wind shadow and the expected output for the next 24 hours
- New: local gusts, small differences between turbines and noise that follows the wind
- New: a one-time message in existing cities that shows the effect of wind shadow
- Changed: hilltops are now the best sites in normal weather. Before, ordinary wind often stopped the turbines there.
- Changed: the forecast panel has a solid background, and "If exported" is now "Profit if all sold"
- Fixed: solar panels and batteries on a turbine keep working when a storm stops it
- Fixed: the Money overview now includes the service budget in wages
- Fixed: upkeep is shown correctly after saving or loading while paused

## 1.1.0 (2026-12-29)

**Money**
- Running costs of wind and solar plants follow their output: 30% of upkeep at zero output, 100% at full power
- On by default. Choose Base game in Options to keep the original upkeep, or Custom for 25% to 100%
- Money overview in the forecast panel: upkeep, export value and balance for each model
- The building panel shows the upkeep you really pay

## 1.0.0 (2026-12-29)

First release for Cities: Skylines II 1.7.

**Wind**
- Dynamic wind speed and direction, with seasonal averages
- Periods of stronger wind and clouds

**Turbines**
- Turbine height effect
- Storm protection for each turbine: throttle, stop and gradual restart
- Realistic rotor speed

**Solar**
- Stronger cloud effect and passing clouds

**Interface**
- 24-hour forecast with adjustable uncertainty
- Turbine details with power curve
- Weather and storm warnings
- Bug report file with email and GitHub buttons
