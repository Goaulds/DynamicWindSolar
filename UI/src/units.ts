import { useLocalization } from "cs2/l10n";
import type { UnitSettings, UnitSystem } from "cs2/l10n";

type Reading = number | null | undefined;

const milesPerKilometre = 0.621371;
const feetPerMetre = 3.28084;
// The game exposes the setting through localization but does not export the enum at runtime.
const freedomUnitSystem: UnitSystem.Freedom = 1;

export function formatUnits(unitSystem: UnitSettings["unitSystem"], unknown = "–") {
    const freedom = unitSystem === freedomUnitSystem;
    const speedFactor = freedom ? milesPerKilometre : 1;
    const speedUnit = freedom ? "mph" : "km/h";
    const lengthFactor = freedom ? feetPerMetre : 1;
    const lengthUnit = freedom ? "ft" : "m";
    const formatSpeed = (value: number, digits = 0) => (value * speedFactor).toFixed(digits);

    return {
        speedUnit,
        speed(value: Reading, digits = 0) {
            return value == null ? unknown : `${formatSpeed(value, digits)} ${speedUnit}`;
        },
        speedRange(low: Reading, high: Reading) {
            return low == null || high == null ? unknown : `${formatSpeed(low)}–${formatSpeed(high)} ${speedUnit}`;
        },
        length(value: Reading) {
            return value == null ? unknown : `${(value * lengthFactor).toFixed(0)} ${lengthUnit}`;
        },
        speedTick(value: number) {
            const label = Math.round(value * speedFactor);
            return { label, kmh: label / speedFactor };
        },
    };
}

export function useUnits(unknown?: string) {
    return formatUnits(useLocalization().unitSettings.unitSystem, unknown);
}
