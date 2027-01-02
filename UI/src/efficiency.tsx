import { bindValue, useValue } from "cs2/api";
import type { ComponentType } from "react";

export const turbineSummarySection = "DynamicWindSolar.Systems.TurbineSummarySection";
const middleSections = bindValue<({ __Type?: string } | null)[]>("selectedInfo", "middleSections", []);

// The game mixes wind and solar into one percentage. The turbine window shows them separately, so its shared row is hidden.
export function withoutTurbineEfficiency(Original: ComponentType<any>): ComponentType<any> {
    return function EfficiencyExceptTurbines(props: any) {
        const sections = useValue(middleSections);
        const turbine = Array.isArray(sections) && sections.some(section => section?.__Type === turbineSummarySection);
        return turbine ? null : <Original {...props} />;
    };
}
