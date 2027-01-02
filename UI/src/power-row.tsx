import { useLocalization } from "cs2/l10n";

type Reading = number | null | undefined;
type Text = (key: string) => string;
const unknown = "-";

export function usePowerText(): Text {
    const { translate } = useLocalization();
    return key => translate(`DynamicWindSolar.FORECAST[${key}]`) ?? unknown;
}

export function powerAmount(value: Reading, unit = "MW"): string {
    if (value == null || !Number.isFinite(value)) return unknown;
    const digits = Math.abs(value) < 0.1 ? 2 : 1;
    return `${value.toFixed(digits).replace(/(\.\d*?[1-9])0+$|\.0+$/, "$1").replace(/\B(?=(\d{3})+(?:\.|$))/g, ",")} ${unit}`;
}

export function nonzero(value: Reading, digits = 0): value is number {
    return value != null && Number.isFinite(value) && Number(Math.abs(value).toFixed(digits)) !== 0;
}

export function signedPercent(value: number, digits = 0): string {
    return `${value < 0 ? "-" : "+"}${Math.abs(value).toFixed(digits).replace(/\.0$/, "")}%`;
}
