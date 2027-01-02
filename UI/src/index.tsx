import { getModule, ModRegistrar } from "cs2/modding";
import type { ComponentType } from "react";
import { ForecastControl } from "./forecast";
import { WindShadowNotice } from "./wind-shadow-notice";
import { TurbineInfo, TurbineSummary } from "./turbine-info";
import { SolarInfo } from "./solar-info";
import { withRunningCost } from "./upkeep";
import { turbineSummarySection, withoutTurbineEfficiency } from "./efficiency";
import { withBatteryDuration } from "./battery-duration";
import { withWindMapControls } from "./wind-map";
import "./DynamicWindSolar-WindMap.svg";

const sectionPath = "game-ui/game/components/selected-info-panel/selected-info-sections/selected-info-sections.tsx";
const sectionsExport = "selectedInfoSectionComponents";
const turbineSection = "DynamicWindSolar.Systems.TurbineInfoSection";
const solarSection = "DynamicWindSolar.Systems.SolarInfoSection";
const upkeepSection = "Game.UI.InGame.UpkeepSection";
const efficiencySection = "Game.UI.InGame.EfficiencySection";
const batterySection = "Game.UI.InGame.BatterySection";
const infomodePath = "game-ui/game/components/infoviews/active-infoview-panel/components/infomode-item/infomode-item.tsx";
const infomodeExport = "InfomodeItem";

const register: ModRegistrar = (moduleRegistry) => {
    moduleRegistry.append("GameTopLeft", ForecastControl);
    moduleRegistry.append("Game", WindShadowNotice);

    try {
        if (getModule(infomodePath, infomodeExport))
            moduleRegistry.extend(infomodePath, infomodeExport, withWindMapControls);
    } catch {
        // The native panel and C# overlay still work without the custom controls.
    }

    try {
        if (!getModule(sectionPath, sectionsExport)) return;
        moduleRegistry.extend(sectionPath, sectionsExport, (components: Record<string, ComponentType<any>>) => {
            components[turbineSection] = TurbineInfo;
            components[turbineSummarySection] = TurbineSummary;
            components[solarSection] = SolarInfo;
            if (components[upkeepSection]) components[upkeepSection] = withRunningCost(components[upkeepSection]);
            if (components[efficiencySection]) components[efficiencySection] = withoutTurbineEfficiency(components[efficiencySection]);
            if (components[batterySection]) components[batterySection] = withBatteryDuration(components[batterySection]);
            return components;
        });
    } catch {
        // The forecast control remains usable if the selected-info module is unavailable.
    }
};

export default register;
