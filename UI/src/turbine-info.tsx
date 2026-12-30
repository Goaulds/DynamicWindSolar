import { useLocalization } from "cs2/l10n";
import { getModule } from "cs2/modding";
import type { InfoRowProps, InfoSectionProps } from "cs2/ui";
import type { ComponentType, PropsWithChildren } from "react";
import { forecastTime } from "./forecast";
import { SolarRows, TrackerRow, type SolarData } from "./solar-info";
import styles from "./turbine-info.module.css";

type Reading = number | null;

interface CurveRow {
    wind: Reading;
    efficiency: Reading;
    output: Reading;
}

interface TurbineData {
    status: string;
    reason?: string;
    windUnknown: boolean;
    wind: Reading;
    windEfficiency: Reading;
    windShadow: Reading;
    windShadowGain: Reading;
    noiseNow: Reading;
    output: Reading;
    rated: Reading;
    fullPower: Reading;
    hubHeight: Reading;
    stormProtection: boolean;
    throttleStart?: Reading;
    cutOut?: Reading;
    restartWind?: Reading;
    restartMinute?: Reading;
    solar: SolarData;
    trackerStatus: string;
    trackerGain: Reading;
    floorLeak?: Reading;
    runningCost?: Reading;
    curve: CurveRow[];
}

const shared = "game-ui/game/components/selected-info-panel/shared-components";
const unknown = "–";

function reading(value: Reading | undefined, digits: number, unit = ""): string {
    return value == null ? unknown : `${value.toFixed(digits)}${unit}`;
}

function output(now: Reading | undefined, rated: Reading, showPercent = false): string {
    const power = `${reading(now, 1)} / ${reading(rated, 1)} MW`;
    return showPercent && now != null && rated != null && rated > 0
        ? `${power} (${reading(100 * now / rated, 0, "%")})`
        : power;
}

function PowerCurve({ rows, wind }: { rows: CurveRow[]; wind: Reading }) {
    let nearest = -1;
    let distance = Infinity;
    if (wind != null) {
        rows.forEach((row, index) => {
            if (row.wind == null) return;
            const difference = Math.abs(row.wind - wind);
            if (difference < distance) {
                nearest = index;
                distance = difference;
            }
        });
    }

    return (
        <div className={styles.curve}>
            <div className={styles.heading}>Power curve</div>
            {rows.length === 0 ? <div>Curve unavailable</div> : (
                <div role="table" aria-label="Power curve">
                    <div className={styles.header} role="row">
                        <span className={styles.wind} role="columnheader">Wind</span>
                        <span className={styles.efficiency} role="columnheader">Efficiency</span>
                        <span className={styles.power} role="columnheader">Output</span>
                    </div>
                    {rows.map((row, index) => {
                        const current = index === nearest;
                        return (
                            <div key={index} className={current ? styles.current : styles.row} role="row"
                                aria-label={current ? "Nearest to current wind" : undefined}>
                                <span className={styles.wind} role="cell">
                                    <span className={styles.marker} aria-hidden="true">{current ? "▶" : ""}</span>
                                    {reading(row.wind, 1, " km/h")}
                                </span>
                                <span className={styles.efficiency} role="cell">
                                    {reading(row.efficiency, 0, "%")}
                                    <span className={styles.track} aria-hidden="true">
                                        <span className={styles.bar} style={{ width: `${row.efficiency ?? 0}%` }} />
                                    </span>
                                </span>
                                <span className={styles.power} role="cell">{reading(row.output, 1, " MW")}</span>
                            </div>
                        );
                    })}
                </div>
            )}
        </div>
    );
}

export function TurbineInfo(data: TurbineData) {
    const { translate } = useLocalization();
    let InfoSection: ComponentType<PropsWithChildren<InfoSectionProps>>;
    let InfoRow: ComponentType<InfoRowProps>;
    try {
        InfoSection = getModule(`${shared}/info-section/info-section.tsx`, "InfoSection");
        InfoRow = getModule(`${shared}/info-row/info-row.tsx`, "InfoRow");
    } catch {
        return null;
    }
    if (!InfoSection || !InfoRow) return null;

    if (!Array.isArray(data.curve)) return null;
    const wind = data.windUnknown ? null : data.wind;
    const status = data.status === "Light wind" && data.windEfficiency != null && data.windEfficiency > 80
        ? "Near full power" : data.status;
    const mixedOutput = data.solar?.rated != null && (data.rated ?? 0) > 0;
    const outputTooltip = mixedOutput
        ? translate("DynamicWindSolar.SOLAR[MixedOutputTooltip]") ?? undefined
        : undefined;

    return (
        <InfoSection disableFocus>
            <InfoRow left="Turbine status" right={status} />
            {data.reason && <div className={styles.reason}>{data.reason}</div>}
            {data.restartMinute != null && <InfoRow left="Forecast restart" right={forecastTime(data.restartMinute)} />}
            <InfoRow left="Wind at turbine height" right={reading(wind, 1, " km/h")}
                tooltip="Displayed wind includes shadow effects and local gusts. Storm protection ignores local gusts." />
            <InfoRow left="Wind efficiency" right={reading(data.windEfficiency, 0, "%")} />
            {data.windShadowGain != null && <InfoRow left="Wind shadow"
                right={`+${reading(data.windShadowGain, 1, " MW")}`} />}
            {data.windShadow != null && <InfoRow left="Wind shadow"
                right={data.windShadow === 0 ? "none" : data.windShadow < 0 ? `+${reading(-data.windShadow, data.windShadow > -1 ? 1 : 0, "%")}`
                    : data.windShadow < 1 ? "<1% loss" : `-${reading(data.windShadow, 0, "%")}`} />}
            {data.noiseNow != null && <InfoRow left={translate("DynamicWindSolar.TURBINE[NoiseNow]", "Noise now") ?? "Noise now"}
                right={reading(data.noiseNow, 0, "%")} />}
            <InfoRow left="Wind output" right={output(data.output, data.rated, true)} tooltip={outputTooltip} />
            <InfoRow left="Full power at" right={reading(data.fullPower, 1, " km/h")} />
            {data.stormProtection && (
                <>
                    <InfoRow left="Throttle starts at" right={reading(data.throttleStart, 1, " km/h")} />
                    <InfoRow left="Cut-out" right={reading(data.cutOut, 1, " km/h")} />
                    <InfoRow left="Restarts below" right={reading(data.restartWind, 1, " km/h")} />
                </>
            )}
            <InfoRow left="Turbine height" right={reading(data.hubHeight, 0, " m")} />
            {(data.solar?.rated != null || data.trackerStatus) && (
                <>
                    <div className={`${styles.heading} ${styles.solarHeading}`}>
                        {translate("DynamicWindSolar.SOLAR[Panels]") ?? unknown}
                    </div>
                    {data.trackerStatus && <TrackerRow status={data.trackerStatus} InfoRow={InfoRow} />}
                    {data.trackerGain != null && <InfoRow left={translate("DynamicWindSolar.SOLAR[TrackerGain]") ?? "Tracker gain now"}
                        right={`+${reading(data.trackerGain, 2, " MW")}`} />}
                    {data.solar?.rated != null && <SolarRows data={data.solar} InfoRow={InfoRow} upgrade outputTooltip={outputTooltip} />}
                </>
            )}
            {data.floorLeak != null && <InfoRow left="Battery floor generation"
                right={data.floorLeak < 0.001 ? "<0.001 MW" : reading(data.floorLeak, 3, " MW")}
                tooltip="Residual generation from keeping the battery available during storm protection. It is excluded from output-based running costs." />}
            {data.runningCost != null && <InfoRow left="Running cost" right={reading(data.runningCost, 0, "%")} />}
            <PowerCurve rows={data.curve} wind={wind} />
        </InfoSection>
    );
}
