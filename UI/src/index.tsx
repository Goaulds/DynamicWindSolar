import { getModule, ModRegistrar } from "cs2/modding";
import type { ComponentType } from "react";
import { ForecastControl } from "./forecast";
import { TurbineInfo } from "./turbine-info";

const sectionPath = "game-ui/game/components/selected-info-panel/selected-info-sections/selected-info-sections.tsx";
const sectionsExport = "selectedInfoSectionComponents";
const turbineSection = "DynamicWindSolar.Systems.TurbineInfoSection";

const register: ModRegistrar = (moduleRegistry) => {
    moduleRegistry.append("GameTopLeft", ForecastControl);

    try {
        if (!getModule(sectionPath, sectionsExport)) return;
        moduleRegistry.extend(sectionPath, sectionsExport, (components: Record<string, ComponentType<any>>) => {
            components[turbineSection] = TurbineInfo;
            return components;
        });
    } catch {
        // The forecast control remains usable if the selected-info module is unavailable.
    }
};

export default register;
