import { useState } from "react";
import { useLocalization } from "cs2/l10n";
import { getModule } from "cs2/modding";
import { Button } from "cs2/ui";
import type { InfoRowProps, InfoSectionProps } from "cs2/ui";
import type { ComponentType, PropsWithChildren } from "react";
import { forecastTime, useClock } from "./clock";
import { powerAmount, usePowerText } from "./power-row";
import { TurbineSolarDetails, TurbineSolarSummary, type SolarData } from "./solar-info";
import { useUnits } from "./units";
import styles from "./turbine-info.module.css";

type Reading = number | null;
type PanelText = (key: string) => string;

interface CurveRow {
    wind: Reading;
    efficiency: Reading;
    output: Reading;
}

interface WindNow {
    wind: Reading;
    windEfficiency: Reading;
    output: Reading;
}

interface TurbineSummaryData extends WindNow {
    status: string;
    windShadow: Reading;
    windShadowGain: Reading;
    rated: Reading;
    yearlyOutput: Reading;
    yearlyShare: Reading;
    siteClimatePending?: boolean;
    siteRating: string;
    siteRatingColor?: string;
    restartMinute: Reading;
    solar: SolarData;
}

interface TurbineDetailsData extends WindNow {
    selection: string;
    reason: string;
    fullPower: Reading;
    stormProtection: boolean;
    throttleStart: Reading;
    cutOut: Reading;
    restartWind: Reading;
    hubHeight: Reading;
    noiseNow: Reading;
    runningCost: Reading;
    floorLeak: Reading;
    solar: SolarData;
    trackerStatus: string;
    trackerGain: Reading;
    curve: CurveRow[];
}

const shared = "game-ui/game/components/selected-info-panel/shared-components";
const unknown = "\u2013";
const panelKey = (key: string) => `DynamicWindSolar.PANEL[${key}]`;

function reading(value: Reading, digits: number, unit = ""): string {
    return value == null ? unknown : `${value.toFixed(digits)}${unit}`;
}

function infoComponents() {
    try {
        const InfoSection: ComponentType<PropsWithChildren<InfoSectionProps>> =
            getModule(`${shared}/info-section/info-section.tsx`, "InfoSection");
        const InfoRow: ComponentType<InfoRowProps> =
            getModule(`${shared}/info-row/info-row.tsx`, "InfoRow");
        if (InfoSection && InfoRow) return { InfoSection, InfoRow };
    } catch {
        return null;
    }
    return null;
}

function shadowReading(data: TurbineSummaryData, text: PanelText) {
    if (data.windShadowGain != null && data.windShadowGain > 0) return `+${reading(data.windShadowGain, 1, " MW")}`;
    const shadow = data.windShadow;
    if (shadow == null || shadow === 0) return null;
    if (shadow < 0) return `+${reading(-shadow, shadow > -1 ? 1 : 0, "%")}`;
    return shadow < 1 ? text("SmallShadowLoss") : `-${reading(shadow, 0, "%")}`;
}

export function TurbineSummary(data: TurbineSummaryData) {
    const { translate } = useLocalization();
    const units = useUnits();
    const { full: clock } = useClock();
    const text = (key: string) => translate(panelKey(key)) ?? unknown;
    const missingSite = text(data.siteClimatePending ? "SiteCalculating" : "SiteUnavailable");
    const forecastText = usePowerText();
    const components = infoComponents();
    if (!components) return null;
    const { InfoSection, InfoRow } = components;
    const hasSolar = data.solar?.rated != null;
    const outputTooltip = hasSolar && (data.rated ?? 0) > 0
        ? translate("DynamicWindSolar.SOLAR[MixedOutputTooltip]") ?? undefined
        : undefined;
    const shadow = shadowReading(data, text);

    return (
        <>
            <InfoSection disableFocus>
                <InfoRow uppercase left={text("Wind")} right={translate(data.status) ?? unknown} />
                <InfoRow subRow left={text("Output")} right={`${reading(data.output, 1)} / ${reading(data.rated, 1)} MW`}
                    tooltip={outputTooltip} />
                <InfoRow subRow left={text("Efficiency")} right={reading(data.windEfficiency, 0, "%")} />
                <InfoRow subRow left={text("WindSpeed")} right={units.speed(data.wind, 1)} tooltip={text("WindTooltip")} />
                {shadow != null && <InfoRow subRow left={text("WindShadowStatus")} right={shadow} />}
                {data.restartMinute != null && <InfoRow subRow left={text("ForecastRestart")}
                    right={forecastTime(data.restartMinute, forecastText, clock)} />}
                <InfoRow subRow left={text("SiteYearlyAverage")} right={data.yearlyOutput != null && data.yearlyShare != null
                    ? text("SiteYearlyValue").replace("{POWER}", powerAmount(data.yearlyOutput))
                        .replace("{SHARE}", String(data.yearlyShare)) : missingSite} />
                <InfoRow subRow left={text("SiteRating")} right={data.siteRating
                    ? <span style={{ color: data.siteRatingColor || undefined }}>{text(data.siteRating)}</span>
                    : missingSite} />
            </InfoSection>
            {hasSolar && <InfoSection disableFocus>
                <TurbineSolarSummary data={data.solar} InfoRow={InfoRow} title={text("Solar")}
                    outputLabel={text("Output")} efficiencyLabel={text("Efficiency")} outputTooltip={outputTooltip} />
            </InfoSection>}
        </>
    );
}

// The center slot of the game's row squeezes the outer texts, so both values share the right side.
function curveValues(efficiency: string, output: string) {
    return <div className={styles.curveValues}>
        <div className={styles.curveEfficiency}>{efficiency}</div>
        <div className={styles.curveOutput}>{output}</div>
    </div>;
}

function PowerCurve({ rows, now, text, InfoRow }: {
    rows: CurveRow[];
    now: CurveRow;
    text: PanelText;
    InfoRow: ComponentType<InfoRowProps>;
}) {
    const units = useUnits();
    return (
        <>
            <InfoRow left={text("PowerCurve")} />
            <InfoRow left={text("Wind")} right={curveValues(text("Efficiency"), text("Output"))} />
            <InfoRow left={`${text("CurveNow")} ${units.speed(now.wind, 1)}`}
                right={curveValues(reading(now.efficiency, 0, "%"), reading(now.output, 1, " MW"))} />
            {rows.map((row, index) => <InfoRow key={index} left={units.speed(row.wind, 1)}
                right={curveValues(reading(row.efficiency, 0, "%"), reading(row.output, 1, " MW"))} />)}
            {rows.length === 0 && <InfoRow left={text("CurveUnavailable")} />}
        </>
    );
}

export function TurbineInfo(data: TurbineDetailsData) {
    const components = infoComponents();
    if (!components || !Array.isArray(data.curve)) return null;
    const { InfoSection, InfoRow } = components;
    return <InfoSection disableFocus>
        <TurbineDetails key={data.selection} data={data} InfoRow={InfoRow} />
    </InfoSection>;
}

function TurbineDetails({ data, InfoRow }: { data: TurbineDetailsData; InfoRow: ComponentType<InfoRowProps> }) {
    const { translate } = useLocalization();
    const units = useUnits();
    const text = (key: string) => translate(panelKey(key)) ?? unknown;
    const [open, setOpen] = useState(false);

    return (
        <>
            <Button className={styles.details} variant="flat" focusKey="dynamicWindSolar.turbineDetails"
                onSelect={() => setOpen(previous => !previous)} aria-expanded={open}>
                <span>{text("Details")}</span>
                <svg className={open ? styles.expanded : undefined} width="12rem" height="12rem" viewBox="0 0 24 24"
                    fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true">
                    <path d="m6 9 6 6 6-6" />
                </svg>
            </Button>
            {open && <>
                {data.reason && <InfoRow left={translate(data.reason) ?? unknown} />}
                <InfoRow left={text("FullPowerAt")} right={units.speed(data.fullPower, 1)} />
                {data.stormProtection && <>
                    <InfoRow left={text("SlowsDownFrom")} right={units.speed(data.throttleStart, 1)} />
                    <InfoRow left={text("StopsAt")} right={units.speed(data.cutOut, 1)}
                        tooltip={text("StormShutdownThresholds")} />
                    <InfoRow left={text("RestartsBelow")} right={units.speed(data.restartWind, 1)} />
                </>}
                <InfoRow left={text("TurbineHeight")} right={units.length(data.hubHeight)} />
                {data.noiseNow != null && <InfoRow left={translate("DynamicWindSolar.TURBINE[NoiseNow]", "Noise now") ?? "Noise now"}
                    right={reading(data.noiseNow, 0, "%")} />}
                {data.runningCost != null && <InfoRow left={text("RunningCost")} right={reading(data.runningCost, 0, "%")} />}
                {data.floorLeak != null && <InfoRow left={text("FloorGeneration")}
                    right={data.floorLeak < 0.001 ? text("SmallFloorGeneration") : reading(data.floorLeak, 3, " MW")}
                    tooltip={text("FloorGenerationTooltip")} />}
                {data.solar?.rated != null && <TurbineSolarDetails data={data.solar} InfoRow={InfoRow}
                    trackerStatus={data.trackerStatus} trackerGain={data.trackerGain} />}
                <PowerCurve rows={data.curve} now={{ wind: data.wind, efficiency: data.windEfficiency, output: data.output }}
                    text={text} InfoRow={InfoRow} />
            </>}
        </>
    );
}
