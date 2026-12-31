import { ReactNode, useLayoutEffect, useMemo, useRef, useState } from "react";
import { bindTrigger, bindTriggerWithArgs, bindValue, useValue } from "cs2/api";
import { time } from "cs2/bindings";
import { Button, Panel, Scrollable, Tooltip } from "cs2/ui";
import styles from "./forecast.module.css";
import { WindMapPlacementLegend } from "./wind-map";

declare const require: {
    context(directory: string, recursive: boolean, pattern: RegExp): {
        (path: string): string;
        keys(): string[];
    };
};
const addOnImages = require.context(".", false, /\.png$/);

type Reading = number | null;
type AlertKind = "Front" | "Storm";
type WasteCause = "bottleneck" | "export" | "unconnected" | "unknown";

type OutputCause = "Switched off" | "Disconnected" | "Wind speed" | "Wind shadow" | "Storm" |
    "Night" | "Sun angle" | "Clouds" | "Snow on panels" | "Building efficiency" |
    "Shared storm limit" | "Live reading adjustment";

interface OutputStage {
    name: OutputCause;
    percent: number;
    share: number;
}

interface CityPowerReading {
    consumption: number;
    production: number;
    missing?: number;
    import: number;
    export: number;
    connected: boolean;
    tradeScale: number;
}

interface CurrentConditions {
    minute: number;
    exactMinute: number;
    speed: Reading;
    heading: Reading;
    wind: Reading;
    solar: Reading;
    ratedWind: Reading;
    ratedSolar: Reading;
    daylightHours: Reading;
    sunrise: Reading;
    sunset: Reading;
    windOff: boolean;
    solarOff: boolean;
    city?: CityPowerReading;
    windReasons?: OutputStage[];
    solarReasons?: OutputStage[];
    stoppedTurbines: number;
    totalTurbines: number;
}

interface ForecastStep {
    minute: number;
    wind: Reading;
    solar: Reading;
    production?: Reading;
    cause?: string;
}

interface ForecastAlert {
    kind: AlertKind;
    windChange?: "Stronger" | "Weaker" | "Change";
    moreClouds?: boolean;
    from: number;
    to: number;
    ongoing: boolean;
    beyondForecast: boolean;
    stoppedNow?: number;
    activeUntil?: Reading;
    stormFront?: Reading;
    stormStart?: number;
    stormEnd?: number;
    peakReduced?: boolean;
    reducedNow?: boolean;
    arrivalFrom: Reading;
    arrivalTo: Reading;
    peakStopped: number;
    totalTurbines: number;
    models: { name: string; count: number }[];
}

interface BatteryPoint {
    minute: number;
    percent: number;
}

interface SmartAlert {
    priority: number;
    text: string;
    tone?: "red" | "amber";
    currentShortage?: boolean;
}

type AlertRow = SmartAlert & { alert?: ForecastAlert };

interface TurbineModel {
    id: number;
    name: string;
    count: number;
    height: Reading;
    now: Reading;
    rated: Reading;
    low: Reading;
    high: Reading;
    status: "Running" | "Throttled" | "Storm stopped" | "Unavailable" | "Switched off" | "Mixed";
    solarCount?: number;
    solarNow?: Reading;
    solarRated?: Reading;
}

interface TurbineHeight {
    id: number;
    name: string;
    height: Reading;
    now: Reading;
    low: Reading;
    high: Reading;
    ratedShare: Reading;
}

interface MoneyValues {
    upkeep: number;
    cityPower: Reading;
    exportPower: Reading;
    billableUnits: Reading;
    exportValue: Reading;
}

interface MoneyPart extends MoneyValues {
    count: number;
    installed: number;
}

interface MoneyModel extends MoneyValues {
    id: number;
    name: string;
    count: number;
    wind?: MoneyPart;
    solar?: MoneyPart;
    installed?: number;
}

interface MoneyForecast extends MoneyValues {
    models: MoneyModel[];
}

interface Forecast {
    exactMinute?: number;
    badge?: boolean;
    empty?: boolean;
    runMinute?: Reading;
    nextRunMinute?: Reading;
    uncertain?: boolean;
    now?: CurrentConditions | null;
    money?: MoneyForecast;
    prevailing?: { speed: Reading; heading: Reading } | null;
    turbineHeights?: TurbineHeight[];
    chart?: ForecastStep[];
    alerts?: ForecastAlert[];
    models?: TurbineModel[];
}

interface Period {
    from: number;
    to: number;
}

interface BatteryReading {
    charge: number;
    capacity: number;
    charging: number;
    discharging: number;
    maxPower: number;
    count: number;
    switchedOff: number;
    hours?: number;
    endTime?: string;
    endCharge?: number;
    forecastChargeTime?: string;
    importAtFullPower?: number;
}

interface PowerForecast {
    wasted?: number;
    wasteCause?: WasteCause;
    sampleMinute?: number;
    smartAlerts?: SmartAlert[];
    battery?: BatteryPoint[];
    batteryNow?: BatteryReading;
    batteryOutlook?: { text: string; tone: "red" | "amber" | "green" | "grey"; lowest: string | null; depletes?: boolean };
    calm?: Period;
}
interface AddOn {
    id: string;
    name: string;
    image: string;
    description: string;
    installed: boolean;
}
const group = "dynamicWindSolar";
const forecastBinding = bindValue<string>(group, "forecast", "{}");
const powerForecastBinding = bindValue<string>(group, "powerForecast", "{}");
const openBinding = bindValue<boolean>(group, "panelOpen", false);
const togglePanel = bindTrigger(group, "togglePanel");
const smartWarningsBinding = bindValue<boolean>(group, "smartWarnings", true);
const smartBadgeBinding = bindValue<boolean>(group, "smartBadge", false);
const toggleSmartWarnings = bindTrigger(group, "toggleSmartWarnings");
const noticeBinding = bindValue<string>(group, "notice", "");
const dismissNotice = bindTrigger(group, "dismissNotice");
const detailsBinding = bindValue<boolean>(group, "forecastDetailsOpen", false);
const toggleDetails = bindTrigger(group, "toggleForecastDetails");
const addOnsBinding = bindValue<string>(group, "addOns", "");
const addOnsOpenBinding = bindValue<boolean>(group, "addOnsOpen", false);
const toggleAddOns = bindTrigger(group, "toggleAddOns");
const getAddOn = bindTriggerWithArgs<[string]>(group, "getAddOn");
const feeBinding = bindValue<number>(group, "electricityFee", -1);
const importPriceBinding = bindValue<number>(group, "importPricePerMegawatt", 0);
const exportPriceBinding = bindValue<number>(group, "exportPricePerMegawatt", 0);
const title = "Wind & solar forecast";
const unknown = "–";
const minutesPerDay = 1440;

const windColor = "#70d6f1";
const batteryColor = "#b5f484";
const mutedColor = "#c0d0da";

const iconShapes = {
    wind: <path d="M3 8h11a2.5 2.5 0 1 0-2.5-2.5M3 12h16a2.5 2.5 0 1 1-2.5 2.5M3 16h8a2.5 2.5 0 1 1-2.5 2.5" />,
    solar: <path d="M12 8a4 4 0 1 0 0 8a4 4 0 1 0 0-8M12 2v3M12 19v3M2 12h3M19 12h3M5 5l2 2M17 17l2 2M19 5l-2 2M7 17l-2 2" />,
    battery: <path d="M3 7h16v10H3zM19 10h2v4h-2M6 12h6" />,
    front: <path d="M7 13a4 4 0 0 1 .5-8a5 5 0 0 1 9.3 1.5a3.3 3.3 0 0 1 .7 6.5zM4 17h11M8 21h11" />,
    storm: <path d="M12 3l10 18H2zM12 10v5M12 18v.5" />,
    cloud: <path d="M7 18a4 4 0 0 1-.5-8 5.5 5.5 0 0 1 10.5 1 3.5 3.5 0 0 1 0 7z" />,
    snow: <path d="M12 3v18M4 7.5l16 9M4 16.5l16-9M9 5l3 3 3-3M9 19l3-3 3 3" />,
    night: <path d="M20 15.5A8.5 8.5 0 0 1 8.5 4 8.5 8.5 0 1 0 20 15.5z" />,
    shadow: <path d="M3 5h8M3 9h15M3 13h18M3 17h15M3 21h8M11 3v20" />,
    switch: <path d="M12 3v9m-4-7a8 8 0 1 0 8 0" />,
    plug: <path d="M9 3v5m6-5v5M7 8h10v3a5 5 0 0 1-10 0zm5 8v5" />,
    efficiency: <path d="M7 19V9m5 10V5m5 14v-7M4 21h16" />,
    chevron: <path d="m6 9 6 6 6-6" />,
    arrowUp: <path d="M12 20V4m-6 6 6-6 6 6" />,
    arrowDown: <path d="M12 4v16m-6-6 6 6 6-6" />,
    chevronRight: <path d="m8 4 8 8-8 8" />,
    chevronLeft: <path d="m16 4-8 8 8 8" />,
    check: <path d="m5 12 4 4L19 6" />,
};

function Icon({ name, color, outline = false }: { name: keyof typeof iconShapes; color?: string; outline?: boolean }) {
    return (
        <svg className={styles.icon} viewBox="0 0 24 24" fill="none" stroke={color ?? "currentColor"} strokeWidth="2"
            strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            {outline && <g stroke="#152029" strokeWidth="6">{iconShapes[name]}</g>}
            {iconShapes[name]}
        </svg>
    );
}

function number(value: Reading, digits = 0): string {
    return value == null ? unknown : value.toFixed(digits);
}

function powerNumber(value: number, digits = Math.abs(value) < 0.1 ? 2 : 1): string {
    return number(value, digits).replace(/(\.\d*?[1-9])0+$|\.0+$/, "$1").replace(/\B(?=(\d{3})+(?:\.|$))/g, ",");
}

function powerAmount(value: Reading, unit = "MW"): string {
    return value == null ? unknown : `${powerNumber(value)} ${unit}`;
}

function moneyAmount(value: Reading, signed = false): string {
    if (value == null) return unknown;
    const rounded = Math.round(Math.abs(value));
    const sign = rounded && value < 0 ? "−" : signed ? "+" : "";
    return `${sign}¢${String(rounded).replace(/\B(?=(\d{3})+$)/g, ",")}`;
}

function cityValue(money: MoneyValues, fee: number): Reading {
    return money.billableUnits === 0 ? 0 : fee < 0 || money.billableUnits == null ? null : money.billableUnits * fee;
}

function resultValue(money: MoneyValues, fee: number): Reading {
    const city = cityValue(money, fee);
    return city == null || money.exportValue == null ? null : city + money.exportValue - money.upkeep;
}

function roundMoney(value: Reading): Reading {
    return value == null ? null : Math.round(value);
}

function Balance({ result }: { result: Reading }) {
    return <strong><MoneyAmount value={result} signed /></strong>;
}

function MoneyAmount({ value, signed = false }: { value: Reading; signed?: boolean }) {
    const color = value == null || Math.round(Math.abs(value)) === 0 ? undefined : value < 0 ? styles.loss : styles.surplus;
    return <span className={color}>{moneyAmount(value, signed && value != null && value > 0)}</span>;
}

type TooltipRow = [name: string, value: string | null];

function ForecastTooltip({ title, rows = [], sentence }: {
    title?: string; rows?: TooltipRow[]; sentence?: string;
}) {
    return <div className={styles.tooltip}>
        {title && <div className={styles.tooltipTitle}>{title}</div>}
        {rows.map(([name, value]) => value && <div key={name} className={styles.tooltipRow}>
            <span>{name}</span><span>{value}</span>
        </div>)}
        {sentence && <div>{sentence}</div>}
    </div>;
}

function powerRow(name: string, value: Reading): TooltipRow {
    if (!value) return [name, null];
    return [name, value > 0 && value < 0.01 ? "<0.01 MW" : powerAmount(value)];
}

function nextHourRow(value: Reading): TooltipRow {
    return ["Next hour", value == null ? null : `about ${powerAmount(value)}`];
}

function MoneyResult({ money, fee }: { money: MoneyForecast; fee: number }) {
    const amounts = roundedMoney(money, fee);
    const rows: TooltipRow[] = [
        ["Sold in the city", amounts.city ? moneyAmount(amounts.city, true) : null],
        ["Exported", amounts.export ? moneyAmount(amounts.export, true) : null],
        ["Upkeep", amounts.upkeep ? moneyAmount(-amounts.upkeep) : null],
        ["Result", amounts.result ? moneyAmount(amounts.result, true) : null],
    ];
    return (
        <section className={styles.money}>
            <Tooltip tooltip={<ForecastTooltip rows={rows} />} disabled={!rows.some(([, value]) => value)}>
                <div className={styles.moneyResult}>
                    <h2 className={styles.heading}>Result now</h2>
                    <Balance result={amounts.result} />
                </div>
            </Tooltip>
        </section>
    );
}

function roundedMoney(row: MoneyValues, fee: number) {
    return {
        city: roundMoney(cityValue(row, fee)),
        export: roundMoney(row.exportValue),
        upkeep: Math.round(row.upkeep),
        result: roundMoney(resultValue(row, fee)),
    };
}

function moneyCells(row: MoneyValues, amounts: ReturnType<typeof roundedMoney>, resultTooltip?: ReactNode): ReactNode[] {
    const balance = <Balance result={amounts.result} />;
    return [
        <Tooltip tooltip={<ForecastTooltip title={powerAmount(row.cityPower)} />} disabled={!row.cityPower}><span><MoneyAmount value={amounts.city} signed /></span></Tooltip>,
        <Tooltip tooltip={<ForecastTooltip title={powerAmount(row.exportPower)} />} disabled={!row.exportPower}><span><MoneyAmount value={amounts.export} signed /></span></Tooltip>,
        <MoneyAmount value={-amounts.upkeep} />,
        resultTooltip ? <Tooltip tooltip={resultTooltip}><span>{balance}</span></Tooltip> : balance,
    ];
}

function moneyPartTooltip(result: Reading, installed: number, panels = false): ReactNode {
    const perMW = result == null || installed <= 0 ? 0 : result / installed;
    const title = Math.round(Math.abs(perMW)) ? `${moneyAmount(perMW)} per installed MW` : undefined;
    return title || panels ? <ForecastTooltip title={title} sentence={panels ? "Panels need a turbine." : undefined} /> : null;
}

function MoneyByModel({ money, fee, imported, importPrice }: {
    money?: MoneyForecast; fee: number; imported: number; importPrice: number;
}) {
    if (!money && imported <= 0) return null;
    const rows: DetailRow[] = [];
    for (const model of money?.models ?? []) {
        const total = roundedMoney(model, fee);
        rows.push({ id: model.id, cells: [model.name, model.count,
            ...moneyCells(model, total, moneyPartTooltip(resultValue(model, fee), model.installed ?? 0))] });
        if (model.wind && model.solar) {
            const solar = roundedMoney(model.solar, fee);
            const wind = roundedMoney(model.wind, fee);
            // Give the rounding remainder to wind so the displayed rows add up in every column.
            if (total.city != null && solar.city != null) wind.city = total.city - solar.city;
            if (total.export != null && solar.export != null) wind.export = total.export - solar.export;
            wind.upkeep = total.upkeep - solar.upkeep;
            if (total.result != null && solar.result != null) wind.result = total.result - solar.result;
            rows.push(
                { id: `${model.id}-wind`, subrow: true, cells: ["Wind", model.wind.count,
                    ...moneyCells(model.wind, wind, moneyPartTooltip(resultValue(model.wind, fee), model.wind.installed))] },
                { id: `${model.id}-solar`, subrow: true, cells: ["Solar panels", model.solar.count,
                    ...moneyCells(model.solar, solar, moneyPartTooltip(resultValue(model.solar, fee), model.solar.installed, true))] },
            );
        }
    }
    if (money && money.models.length > 1) {
        const count = money.models.reduce((sum, row) => sum + row.count, 0);
        const installed = money.models.reduce((sum, row) => sum + (row.installed ?? 0), 0);
        rows.push({ id: -1, cells: ["Total", count,
            ...moneyCells(money, roundedMoney(money, fee), moneyPartTooltip(resultValue(money, fee), installed))] });
    }
    return (
        <section className={`${styles.section} ${styles.moneyDetails}`}>
            <h2 className={styles.heading}>Money by model</h2>
            {money && <DetailTable label="Money by model" headings={["Model", "No.", "Service Fee", "Export", "Upkeep", "Result"]}
                widths={[22, 7, 18, 17, 17, 19]} rows={rows} />}
            {imported > 0 && <div className={styles.cityImport}>
                <TradeAmount label="Import of the city" flow={imported} price={importPrice} importing />
            </div>}
        </section>
    );
}
function axisMaximum(peak: number): number {
    if (peak <= 1) return 1;
    const unit = Math.pow(10, Math.floor(Math.log10(peak)));
    return [1, 1.5, 2, 3, 4, 5, 6, 8, 10].map(step => step * unit).find(value => value >= peak) ?? 10 * unit;
}

function parseForecast<T>(json: string): Partial<T> {
    try {
        return JSON.parse(json) ?? {};
    } catch {
        return {};
    }
}

function localClock(minute: number): string {
    const time = ((Math.floor(minute) % minutesPerDay) + minutesPerDay) % minutesPerDay;
    const hours = Math.floor(time / 60).toString().padStart(2, "0");
    const minutes = (time % 60).toString().padStart(2, "0");
    return `${hours}:${minutes}`;
}

function forecastDay(minute: number): string {
    const day = Math.floor(minute / minutesPerDay);
    if (day === 0) return "Today";
    if (day === 1) return "Tomorrow";
    return `Day +${day}`;
}

export function forecastTime(minute: number): string {
    return `${forecastDay(minute)} ${localClock(minute)}`;
}

function frontWeather(alert: ForecastAlert): string {
    const clouds = alert.moreClouds === true;
    if (alert.windChange === "Stronger") return clouds ? "Stronger wind and clouds" : "Stronger wind";
    if (alert.windChange === "Weaker") return clouds ? "Weaker wind and clouds" : "Weaker wind";
    return clouds ? "Wind turns, more clouds" : "Wind turns";
}

function stripTime(minute: number): string {
    return minute < minutesPerDay ? localClock(minute) : `${forecastDay(minute).toLowerCase()} ${localClock(minute)}`;
}

function stripEndTime(from: number, to: number): string {
    return Math.floor(from / minutesPerDay) === Math.floor(to / minutesPerDay) ? localClock(to) : stripTime(to);
}

function frontStrip(alert: ForecastAlert): string {
    const text = frontWeather(alert);
    if (alert.ongoing) return alert.beyondForecast ? text : `${text} until ${stripTime(alert.to)}`;
    const end = alert.beyondForecast ? "" : ` to ${stripEndTime(alert.from, alert.to)}`;
    return `${text} likely from ${stripTime(alert.from)}${end}`;
}

function stormStrip(alert: ForecastAlert): string {
    if (!alert.ongoing) {
        const end = alert.beyondForecast ? "" : ` to ${stripEndTime(alert.from, alert.to)}`;
        const effect = alert.peakStopped > 0 ? "may stop" :
            alert.peakReduced ? "may run at reduced power" : "near their limit";
        return `Storm likely from ${stripTime(alert.from)}${end}, turbines ${effect}`;
    }
    const stopped = alert.stoppedNow ?? 0;
    const text = stopped > 0 ? `Storm: wind too strong, ${stopped} of ${alert.totalTurbines} turbines stopped` :
        alert.reducedNow ? "Storm: strong wind, turbines run at reduced power" :
            "Storm: strong wind, turbines near their limit";
    return alert.activeUntil == null ? text : `${text} until about ${stripTime(alert.activeUntil)}`;
}

function WindHeading({ value }: { value: Reading }) {
    const directions = ["north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest"];
    const heading = value == null ? null : ((value % 360) + 360) % 360;
    const direction = heading == null ? "Wind direction unknown" :
        `Wind heading ${directions[Math.round(heading / 45) % directions.length]}`;
    return (
        <Tooltip tooltip={<ForecastTooltip sentence={direction} />}>
            <span className={styles.direction} aria-label={direction}
                style={heading == null ? undefined : { transform: `rotate(${heading}deg)` }}>
                {heading == null ? unknown : <Icon name="arrowUp" />}
            </span>
        </Tooltip>
    );
}

function WindReading({ now }: { now: CurrentConditions }) {
    return (
        <span className={styles.windReading}>
            <span>{now.speed == null ? unknown : `${number(now.speed)} km/h`}</span>
            <WindHeading value={now.heading} />
        </span>
    );
}

function daylight(now: CurrentConditions): string | null {
    if (now.sunrise != null && now.sunset != null) {
        return `${localClock(now.sunrise)} - ${localClock(now.sunset)}`;
    }
    return now.daylightHours === 24 ? "All day" : null;
}

const causeLabels: Record<OutputCause, [string, keyof typeof iconShapes]> = {
    "Switched off": ["Switched off", "switch"],
    "Disconnected": ["Disconnected", "plug"],
    "Wind speed": ["Weak wind", "wind"],
    "Wind shadow": ["Wind shadow", "shadow"],
    "Storm": ["Storm", "storm"],
    "Night": ["Night", "night"],
    "Sun angle": ["Low sun", "solar"],
    "Clouds": ["Clouds", "cloud"],
    "Snow on panels": ["Snow", "snow"],
    "Building efficiency": ["Efficiency", "efficiency"],
    "Shared storm limit": ["Storm", "storm"],
    "Live reading adjustment": ["Live reading adjustment", "efficiency"],
};

function changePercent(value: number, digits = 1): string {
    if (Math.abs(value) < 0.05) return "0%";
    return `${value < 0 ? "−" : "+"}${number(Math.abs(value), digits).replace(/\.0$/, "")}%`;
}

// Medium wind is normal, so it is only named as a cause when it takes most of the output.
const weakWindPercent = -60;

function reasonParts(stages: OutputStage[], value: Reading, capacity: Reading, stormNote = false): ReactNode[] {
    if (value == null || !capacity || value >= 0.99 * capacity) return [];
    const limit = stormNote ? 2 : 3;
    return stages.filter(stage => stage.share >= 0.005 && stage.name !== "Live reading adjustment")
        .filter(stage => Math.round(Math.abs(stage.percent)) > 0)
        .filter(stage => stage.name !== "Wind speed" || stage.percent <= weakWindPercent)
        .sort((a, b) => b.share - a.share)
        .slice(0, limit)
        .filter((stage, index) => index < limit - 1 || stage.percent <= -5)
        .map(stage => {
            const [label, icon] = causeLabels[stage.name];
            const text = stage.name === "Night" || stage.name === "Switched off" ?
                label : `${label} ${changePercent(stage.percent, 0)}`;
            return <span key={stage.name} className={styles.cause}><Icon name={icon} /><span>{text}</span></span>;
        });
}

function GaugeNotes({ parts, noteRef, inline }: {
    parts: ReactNode[]; noteRef: React.RefObject<HTMLDivElement>; inline: boolean;
}) {
    return <div className={styles.gaugeNotes} data-inline={inline}>
        <div ref={noteRef} className={styles.noteContent}>
            {parts.map((part, index) => (
                <span key={index} className={styles.notePart}>
                    {index > 0 && <span className={styles.noteSeparator}> · </span>}{part}
                </span>
            ))}
        </div>
    </div>;
}

function outputLosses(stages: OutputStage[], value: number, capacity: number): TooltipRow[] {
    const displayed = (mw: number) => Math.round(100 * Number(mw.toFixed(mw < 0.1 ? 2 : 1)));
    const total = displayed(capacity) - displayed(value);
    if (total <= 0) return [];

    const grouped = new Map<string, number>();
    for (const stage of stages) {
        if (stage.share <= 0 || stage.name === "Live reading adjustment") continue;
        const [name] = causeLabels[stage.name];
        grouped.set(name, (grouped.get(name) ?? 0) + stage.share * capacity);
    }
    const losses = Array.from(grouped, ([name, mw]) => ({ name, mw }));
    if (losses.length === 0) losses.push({ name: "Output loss", mw: total / 100 });
    const largest = losses.reduce((a, b) => a.mw >= b.mw ? a : b);
    // The largest loss absorbs the difference between the estimate and the live reading.
    let remaining = total;
    const amounts = losses.map(loss => {
        if (loss === largest) return 0;
        const amount = Math.min(remaining, Math.round(loss.mw * 10) * 10);
        remaining -= amount;
        return amount;
    });
    amounts[losses.indexOf(largest)] = remaining;
    return losses.map(({ name }, index) => [name, amounts[index] ? `-${powerNumber(amounts[index] / 100, 2)} MW` : null]);
}

function outputTooltip(stages: OutputStage[], value: Reading, capacity: Reading, next: Reading, daylightTime?: string | null) {
    if (value == null || capacity == null) return <ForecastTooltip sentence="Output reading unavailable." />;
    const losses = outputLosses(stages, value, capacity);
    return <ForecastTooltip title={`${powerNumber(value)} of ${powerAmount(capacity)}`}
        rows={[...losses, nextHourRow(next), ["Daylight", daylightTime ?? null]]}
        sentence={losses.length === 0 ? "Running at full power." : undefined} />;
}

// Five bands from low to high, like the bars of the game's own electricity panel.
const gaugeBands = {
    wind: ["#3b5b9d", "#3a7fc4", "#3aa5dc", "#4fcbe6", "#8ceee6"],
    solar: ["#a8483a", "#d06a35", "#ea9238", "#f8b945", "#ffe272"],
    battery: ["#d9503f", "#ea8a3c", "#efc648", "#a9d65a", "#5fb84e"],
    off: ["#4d5b65", "#596873", "#657581", "#71828f", "#7d8f9d"],
};

type PowerTone = "green" | "orange" | "grey";

function PowerIndicator({ direction, tone, count = 1, paused = false }: {
    direction: "up" | "down" | "right" | "left";
    tone: PowerTone;
    count?: number;
    paused?: boolean;
}) {
    const flow = direction === "right" || direction === "left";
    const name = direction === "up" ? "arrowUp" : direction === "down" ? "arrowDown" :
        direction === "right" ? "chevronRight" : "chevronLeft";
    return <span className={flow ? styles.flowIndicator : styles.powerIndicator} data-power-tone={tone} data-paused={paused}>
        {Array.from({ length: count }, (_, index) => <Icon key={index} name={name} outline={flow} />)}
    </span>;
}

function useGaugeSize(current: string, capacity: string, visible: boolean, notes?: ReactNode[]) {
    const track = useRef<HTMLDivElement>(null);
    const label = useRef<HTMLElement>(null);
    const limits = useRef<HTMLDivElement>(null);
    const note = useRef<HTMLDivElement>(null);
    const [size, setSize] = useState({ trackWidth: 0, trackHeight: 0, labelWidth: 0, inlineNote: false });
    useLayoutEffect(() => {
        const bar = track.current;
        const text = label.current;
        const noteContent = note.current;
        const noteParts = Array.from(noteContent?.children ?? []);
        const [min, max] = Array.from(limits.current?.children ?? []);
        if (!bar || !text) return;
        const update = () => {
            const { width: trackWidth, height: trackHeight } = bar.getBoundingClientRect();
            const labelWidth = text.getBoundingClientRect().width;
            const inlineNote = !!(noteContent && min && max &&
                noteParts.reduce((width, part) => width + part.getBoundingClientRect().width, 0) +
                2 * Math.max(min.getBoundingClientRect().width, max.getBoundingClientRect().width) + trackHeight <= trackWidth);
            setSize(previous => previous.trackWidth === trackWidth && previous.trackHeight === trackHeight &&
                previous.labelWidth === labelWidth && previous.inlineNote === inlineNote
                ? previous : { trackWidth, trackHeight, labelWidth, inlineNote });
        };
        update();
        const observer = typeof ResizeObserver === "undefined" ? undefined : new ResizeObserver(update);
        observer?.observe(bar);
        observer?.observe(text);
        if (noteContent) observer?.observe(noteContent);
        for (const part of noteParts) observer?.observe(part);
        if (min) observer?.observe(min);
        if (max) observer?.observe(max);
        window.addEventListener("resize", update);
        return () => {
            observer?.disconnect();
            window.removeEventListener("resize", update);
        };
    }, [current, capacity, visible, notes]);
    return { track, label, limits, note, ...size };
}

function Gauge({ kind, label, value, capacity, unit = "MW", off = false, notes, detail, tooltip,
    next, flow, paused, stormStop }: {
    kind: "wind" | "solar" | "battery";
    label: string;
    value: Reading;
    capacity: Reading;
    unit?: "MW" | "MWh";
    off?: boolean;
    notes?: ReactNode[];
    detail?: ReactNode;
    tooltip: ReactNode;
    next?: Reading;
    flow?: { value: number; limit: number };
    paused?: boolean;
    stormStop?: boolean;
}) {
    const position = Math.min(100, Math.max(0, capacity ? 100 * (value ?? 0) / capacity : 0));
    const current = powerAmount(value, unit);
    const visible = capacity != null && capacity > 0;
    const maximum = powerAmount(capacity, unit);
    const hasNotes = !!notes?.length;
    const size = useGaugeSize(current, maximum, visible, notes);
    const rem = size.trackHeight / 12;
    const pointerInset = size.trackWidth ? 6 * rem / size.trackWidth * 100 : 1.6;
    const pointerPosition = Math.min(100 - pointerInset, Math.max(pointerInset, position));
    const labelInset = size.trackWidth ? size.labelWidth / 2 / size.trackWidth * 100 : current.length;
    const labelPosition = Math.min(100 - labelInset, Math.max(labelInset, pointerPosition));
    const delta = next != null && value != null ? next - value : 0;
    const roomAfterValue = size.trackWidth * (1 - labelPosition / 100) - size.labelWidth / 2;
    const showTrend = !off && !!capacity && Math.abs(delta) >= 0.05 * capacity && roomAfterValue >= 14 * rem;
    const trendUp = delta > 0;
    const flowValue = flow?.value ?? 0;
    const flowRatio = flow && flow.limit > 0 ? Math.abs(flowValue) / flow.limit : 0;
    const flowCount = flowRatio < 0.25 ? 1 : flowRatio < 0.6 ? 2 : 3;
    const flowSpace = (flowCount * 9 + 8) * rem;
    const pointerX = size.trackWidth * pointerPosition / 100;
    const rightRoom = size.trackWidth - pointerX;
    const showFlow = !off && flowRatio > 0 && rem > 0 && Math.max(pointerX, rightRoom) >= flowSpace;
    const flowRight = flowValue > 0;
    const onRight = flowRight ? rightRoom >= flowSpace : pointerX < flowSpace;
    if (!visible && !(kind === "battery" && off)) return null;
    return (
        <section className={styles.gauge} aria-label={label} data-kind={kind} data-off={off}>
            <h2 className={styles.heading}><Icon name={kind} /><span>{label}</span></h2>
            {visible && <>
                <Tooltip tooltip={tooltip} direction="up" anchorElRef={size.track}>
                    <div>
                        <div ref={size.track} className={styles.gaugeTrack} data-storm-stop={stormStop}>
                            <div className={styles.gaugeBands}>
                                {gaugeBands[off ? "off" : kind].map(color =>
                                    <div key={color} className={styles.gaugeBand} style={{ backgroundColor: color }} />)}
                            </div>
                            <div className={styles.gaugeShade}
                                style={{ left: `${position}%`, width: `${100 - position}%` }} />
                            {value != null && <div className={styles.pointer} style={{ left: `${pointerPosition}%` }} />}
                            {showFlow && <div className={styles.gaugeFlow} data-side={onRight ? "right" : "left"}
                                style={{ left: `${pointerPosition}%` }}>
                                <PowerIndicator direction={flowRight ? "right" : "left"} tone={flowRight ? "green" : "orange"}
                                    count={flowCount} paused={paused} />
                            </div>}
                            <div className={styles.gaugeValue} style={{ left: `${labelPosition}%` }}>
                                <strong ref={size.label}>{current}</strong>
                                {showTrend && <span className={styles.gaugeTrend}>
                                    <PowerIndicator direction={trendUp ? "up" : "down"} tone={trendUp ? "green" : "orange"} />
                                </span>}
                            </div>
                        </div>
                    </div>
                </Tooltip>
                <div ref={size.limits} className={styles.gaugeLimits}>
                    <span>0</span>
                    <span>{maximum}</span>
                    {hasNotes && notes && <GaugeNotes parts={notes} noteRef={size.note} inline={size.inlineNote} />}
                </div>
            </>}
            {detail}
        </section>
    );
}

const cityBands = [
    { width: "40%", color: "#ff501b" },
    { width: "10%", color: "#ff861d" },
    { width: "10%", color: "#79b818" },
    { width: "40%", color: "#4b9233" },
];

function CityMeter({ label, position, trade = false, net = 0, limit = 10, paused = false, children, tooltip }: {
    label: string;
    position: Reading;
    trade?: boolean;
    net?: number;
    limit?: number;
    paused?: boolean;
    children: ReactNode;
    tooltip?: ReactNode;
}) {
    const pointer = position == null ? null : Math.max(0, Math.min(100, position));
    const flowWidth = trade && pointer != null ? Math.abs(pointer - 50) : 0;
    const flowRatio = Math.abs(net) / limit;
    const flowCount = flowRatio < 0.25 ? 1 : flowRatio < 0.6 ? 2 : 3;
    const track = (
        <div className={styles.cityTrack}>
            <div className={styles.gaugeBands}>
                {cityBands.map(({ width, color }) => <div key={color} style={{
                    width, backgroundColor: pointer == null ? "#657581" : color,
                }} />)}
            </div>
            {trade && <div className={styles.tradeZero} />}
            {flowWidth > 0 && <div className={styles.tradeFlow}
                style={{ left: `${net < 0 ? pointer : 50}%`, width: `${flowWidth}%` }}>
                <PowerIndicator direction={net < 0 ? "left" : "right"} tone={net < 0 ? "orange" : "green"}
                    count={flowCount} paused={paused} />
            </div>}
            {pointer != null && <div className={styles.pointer} style={{ left: `${pointer}%` }} />}
        </div>
    );
    return (
        <section className={styles.cityMeter} aria-label={label}>
            <h2 className={styles.heading}>{label}</h2>
            {tooltip ? <Tooltip tooltip={tooltip} direction="up">{track}</Tooltip> : track}
            <div className={styles.cityReadings}>{children}</div>
        </section>
    );
}

function tradeTooltip(price: number) {
    return <ForecastTooltip rows={[["Price", price ? `${moneyAmount(price)} per MW` : null]]}
        sentence="Per month, at the current flow." />;
}

function TradeAmount({ label, flow, price, importing = false }: {
    label: string; flow: number; price: number; importing?: boolean;
}) {
    return <span className={styles.inlineRow}>
        <span className={styles.readingAmount}>{label}: {flow > 0 && flow < 0.01 ? "<0.01 MW" : powerAmount(flow)}</span>
        {flow > 0 && <>
            <span className={styles.tradeSeparator}> · </span>
            <Tooltip tooltip={tradeTooltip(price)}>
                <span className={styles.readingAmount}><MoneyAmount value={flow * price * (importing ? -1 : 1)} signed /></span>
            </Tooltip>
        </>}
    </span>;
}

function WastedPower({ wasted, cause }: { wasted: number; cause?: WasteCause }) {
    const amount = `${number(wasted)} MW wasted`;
    const text = cause === "bottleneck" ? `Bottleneck: ${amount}` :
        cause === "export" ? `Export is full: ${amount}` :
        cause === "unconnected" ? `${amount}: no outside connection` : amount;
    const hint = cause === "bottleneck" ? "A power line is full. Add another line or a transformer." :
        cause === "export" ? "The outside power line is full. Add another line to the edge of the map." :
        cause === "unconnected" ? "Connect a power line to the edge of the map to sell it." : undefined;
    const row = <div className={styles.wastedPower}><span>{text}</span></div>;
    return hint ? <Tooltip tooltip={<ForecastTooltip sentence={hint} />}>{row}</Tooltip> : row;
}

function CityPower({ city, nextProduction, importPrice, exportPrice, paused, power }: {
    city?: CityPowerReading; nextProduction: Reading; importPrice: number; exportPrice: number; paused: boolean;
    power: PowerForecast;
}) {
    const production = city?.production ?? null;
    const consumption = city?.consumption ?? null;
    const availability = production == null || consumption == null ? null :
        consumption > 0 ? 50 * production / consumption : production > 0 ? 100 : 50;
    const delta = nextProduction != null && production != null ? nextProduction - production : 0;
    const trend = Math.abs(delta) >= Math.max(0.05, 0.05 * (production ?? 0));
    const net = city ? city.export - city.import : 0;
    const limit = city?.tradeScale ?? 10;
    const difference = production != null && consumption != null ? production - consumption : 0;
    const missing = Math.max(city?.missing ?? 0, -difference);
    const availabilityRows: TooltipRow[] = [powerRow("Production", production), powerRow("Consumption", consumption),
        missing > 0 ? powerRow("Missing", missing) : powerRow("Surplus", Math.max(0, difference))];
    return (
        <>
            <CityMeter label="Electricity availability" position={availability}
                tooltip={availabilityRows.some(([, value]) => value) ? <ForecastTooltip rows={availabilityRows} /> : undefined}>
                <span>Consumption: {powerAmount(consumption)}</span>
                <span className={styles.productionReading}><span>Production: {powerAmount(production)}</span>
                    {trend && <Tooltip tooltip={<ForecastTooltip rows={[nextHourRow(nextProduction)]} />}>
                        <PowerIndicator direction={delta > 0 ? "up" : "down"} tone={delta > 0 ? "green" : "orange"} />
                    </Tooltip>}
                </span>
            </CityMeter>
            <CityMeter label="Electricity trade" position={city?.connected ? 50 + 50 * net / limit : null}
                trade net={net} limit={limit} paused={paused}
                tooltip={net !== 0 ? tradeTooltip(net < 0 ? importPrice : exportPrice) : undefined}>
                {city?.connected ? <>
                    <TradeAmount label="Import" flow={city.import} price={importPrice} importing />
                    <TradeAmount label="Export" flow={city.export} price={exportPrice} />
                </> : <span>{city ? "No outside connection" : "Trade reading unavailable"}</span>}
            </CityMeter>
            {power.wasted != null && <WastedPower wasted={power.wasted} cause={power.wasteCause} />}
        </>
    );
}

function BatteryStatus({ battery, flow, hasForecast }: {
    battery: BatteryReading; flow: number; hasForecast?: boolean;
}) {
    if (flow === 0) return <div data-power-tone="grey">{battery.charge >= battery.capacity ? "Full" : "Idle"}</div>;
    const charging = flow > 0;
    const magnitude = Math.abs(flow);
    const amount = magnitude < 0.01 ? "<0.01 MW" : powerAmount(magnitude);
    const rate = `${charging ? "Charging +" : "Discharging -"}${amount}`;
    const hours = battery.hours;
    const duration = hours == null ? null : hours > 24 ? `${Math.ceil(hours / 24)} days` :
        `${hours < 1 ? "<1" : number(hours)} h${battery.endTime ? ` (${battery.endTime})` : ""}`;
    const tone = charging ? "green" : "orange";
    const goal = battery.endCharge != null ? `${charging ? "up" : "down"} to ${number(battery.endCharge)} MWh` : charging ? "full" : "empty";
    const timing = charging && battery.forecastChargeTime ? `${goal} around ${battery.forecastChargeTime}` :
        (!charging && hasForecast) || !duration ? null : `${goal} in ${duration} at this rate`;
    return <div className={styles.batteryRate}>
        <PowerIndicator direction={charging ? "up" : "down"} tone={tone} />
        <span data-power-tone={tone}>{rate}</span>
        {timing && <span className={styles.batteryDuration}>{` · ${timing}`}</span>}
    </div>;
}

function nextHour(steps: ForecastStep[], minute: number, kind: "wind" | "solar" | "production"): Reading {
    const target = minute + 60;
    const index = steps.findIndex(step => step.minute >= target);
    if (index < 0) return null;
    const next = steps[index];
    if (next.minute === target) return next[kind] ?? null;
    const previous = steps[index - 1];
    const from = previous?.[kind], to = next[kind];
    return from == null || to == null ? null :
        from + (to - from) * (target - previous.minute) / (next.minute - previous.minute);
}

function CurrentPower({ now, power, steps, importPrice, exportPrice }: {
    now: CurrentConditions; power: PowerForecast; steps: ForecastStep[];
    importPrice: number; exportPrice: number;
}) {
    const paused = useValue(time.simulationPaused$);
    const battery = power.batteryNow;
    const flow = battery ? battery.charging - battery.discharging : 0;
    const outlook = power.batteryOutlook;
    const windReasons = now.windReasons ?? [];
    const solarReasons = now.solarReasons ?? [];
    const stormLoss = windReasons.find(stage => stage.name === "Storm")?.percent ?? 0;
    const storm = now.stoppedTurbines > 0 ? `Too strong: ${now.stoppedTurbines} of ${now.totalTurbines} stopped` :
        stormLoss <= -0.5 ? `Storm limit -${number(Math.abs(stormLoss))}%` : undefined;
    const stormStop = now.wind === 0 && now.stoppedTurbines > 0;
    const windReading = <WindReading now={now} />;
    const nextWind = nextHour(steps, now.exactMinute, "wind");
    const nextSolar = nextHour(steps, now.exactMinute, "solar");
    return (
        <div className={styles.current}>
            <CityPower city={now.city} paused={paused} importPrice={importPrice} exportPrice={exportPrice} power={power}
                nextProduction={nextHour(steps, now.exactMinute, "production")} />
            <Gauge kind="wind" label="Wind power" value={now.wind} capacity={now.ratedWind}
                next={nextWind}
                off={now.windOff} stormStop={stormStop}
                notes={[windReading, ...reasonParts(windReasons.filter(stage => stage.name !== "Storm"),
                    now.wind, now.ratedWind, !!storm)]}
                detail={storm && <div className={`${styles.stormNote} ${styles.cause}`} data-storm-stop={stormStop}>
                        <Icon name="storm" /><span>{storm}</span>
                    </div>}
                tooltip={outputTooltip(windReasons, now.wind, now.ratedWind, nextWind)} />
            <Gauge kind="solar" label="Solar power" value={now.solar} capacity={now.ratedSolar}
                next={nextSolar}
                off={now.solarOff} notes={reasonParts(solarReasons, now.solar, now.ratedSolar)}
                tooltip={outputTooltip(solarReasons, now.solar, now.ratedSolar, nextSolar, daylight(now))} />
            {battery && <Gauge kind="battery" label="Battery charge" value={battery.charge} capacity={battery.capacity} unit="MWh"
                flow={{ value: flow, limit: battery.maxPower }} paused={paused}
                off={battery.capacity <= 0} detail={<div className={styles.batteryStatus}>
                    {battery.capacity <= 0 ? <div data-power-tone="grey">Switched off</div> : <>
                        <BatteryStatus battery={battery} flow={flow} hasForecast={outlook?.text != null} />
                        {battery.importAtFullPower != null && <div data-power-tone="grey">
                            {`At full power · ${powerAmount(battery.importAtFullPower)} imported`}
                        </div>}
                        <div className={styles.batteryOutlook} data-tone={outlook?.tone}>
                            {outlook && outlook.tone !== "grey" && <Icon name={outlook.tone === "green" ? "check" : "storm"} />}
                            <span>{outlook?.text ?? "Forecast in a few minutes"}</span>
                        </div>
                        {battery.switchedOff > 0 && <div data-power-tone="grey">
                            {`${battery.switchedOff} of ${battery.count} switched off`}
                        </div>}
                    </>}
                </div>} tooltip={<ForecastTooltip title={`${powerNumber(battery.charge)} of ${powerAmount(battery.capacity, "MWh")}`}
                    rows={[
                        ["Now", flow ? `${flow > 0 ? "+" : "-"}${Math.abs(flow) < 0.01 ? "<0.01 MW" : powerAmount(Math.abs(flow))}` : null],
                        ["Lowest", outlook?.lowest ?? null],
                    ]}
                    sentence={outlook?.tone === "green" && !outlook.lowest ? "Stays full for the next 24 h." : undefined} />} />}
        </div>
    );
}

function alertRows(alerts: ForecastAlert[], smart: SmartAlert[], enabled: boolean, missing: number): AlertRow[] {
    const rows: AlertRow[] = alerts.map(alert => ({
        alert,
        priority: alert.kind === "Storm" ? 2 : 5,
        text: alert.kind === "Front" ? frontStrip(alert) : stormStrip(alert),
        tone: alert.kind === "Storm" && (alert.stoppedNow ?? 0) > 0 && alert.stoppedNow === alert.totalTurbines
            ? "red" : undefined,
    }));
    if (enabled) rows.push(...smart);
    if (missing > 0 && !rows.some(row => row.currentShortage)) {
        rows.push({ priority: -2, tone: "red",
            text: `Not enough electricity: ${missing < 0.01 ? "<0.01 MW" : powerAmount(missing)} missing` });
    }
    return rows.sort((a, b) => a.priority - b.priority).slice(0, 3);
}

function alertDetails(alert: ForecastAlert | undefined): ReactNode {
    if (!alert) return null;
    if (alert.kind === "Storm") return alert.peakStopped === 0 ? null : <ForecastTooltip
        title={`Up to ${alert.peakStopped} of ${alert.totalTurbines} may stop`}
        rows={alert.models.map(model => [model.name, `×${model.count}`])} />;
    if (alert.arrivalFrom == null || alert.arrivalTo == null) return null;
    return <ForecastTooltip rows={[["May start", `${stripTime(alert.arrivalFrom)} - ${stripEndTime(alert.arrivalFrom, alert.arrivalTo)}`]]} />;
}

function AlertList({ rows }: { rows: AlertRow[] }) {
    if (rows.length === 0) return null;
    return (
        <section className={styles.alerts} aria-label="Forecast alerts">
            {rows.map((row, index) => {
                const { alert, priority, tone } = row;
                const color = tone === "amber" ? styles.amber :
                    tone === "red" || priority < 2 ? styles.danger : priority < 4 ? styles.amber : priority === 4 ? styles.cloudy : styles.front;
                const icon = priority < 3 ? "storm" : priority === 3 ? "wind" : "front";
                const details = alertDetails(alert);
                const strip = <div className={ `${styles.alert} ${color}` }><Icon name={icon} /><span>{row.text}</span></div>;
                return details ? <Tooltip key={index} tooltip={details}>{strip}</Tooltip> : <div key={index}>{strip}</div>;
            })}
        </section>
    );
}

interface WeatherPeriod extends Period {
    label: "Calm" | "Storm" | "Strong wind" | "Weak wind" | "Change";
    tooltip: string;
}

interface PlotPeriod extends WeatherPeriod {
    lane: number;
    center: number;
}

function remainingPeriods(period: Period, blocked: Period[]): Period[] {
    return blocked.reduce<Period[]>((windows, block) => windows.flatMap(window => {
        if (window.to <= block.from || window.from >= block.to) return [window];
        const remaining: Period[] = [];
        if (window.from < block.from) remaining.push({ from: window.from, to: block.from });
        if (window.to > block.to) remaining.push({ from: block.to, to: window.to });
        return remaining;
    }), [period]);
}

function forecastWeather(alerts: ForecastAlert[], power: PowerForecast, minute: number, offset: number) {
    const storms: ForecastAlert[] = [];
    for (const alert of alerts) {
        if (alert.kind !== "Storm") continue;
        const previous = storms[storms.length - 1];
        if (previous && previous.stormFront != null && previous.stormFront === alert.stormFront &&
            previous.stormEnd != null && alert.stormStart != null && alert.stormStart - previous.stormEnd <= 3 / 24) {
            const models = new Map(previous.models.map(model => [model.name, model.count]));
            for (const model of alert.models)
                models.set(model.name, Math.max(model.count, models.get(model.name) ?? 0));
            storms[storms.length - 1] = {
                ...previous,
                to: alert.to,
                stormEnd: alert.stormEnd,
                activeUntil: previous.activeUntil === previous.to
                    ? (alert.beyondForecast ? null : alert.to) : previous.activeUntil,
                beyondForecast: alert.beyondForecast,
                peakStopped: Math.max(previous.peakStopped, alert.peakStopped),
                peakReduced: previous.peakReduced || alert.peakReduced,
                models: Array.from(models, ([name, count]) => ({ name, count })),
            };
        } else {
            storms.push(alert);
        }
    }
    const calm = power.calm;
    const calmPeriods = calm ? remainingPeriods({ from: calm.from + offset, to: calm.to + offset }, storms) : [];
    const severePeriods = [...storms, ...calmPeriods];
    const periods: WeatherPeriod[] = [
        ...storms.map(alert => ({ from: alert.from, to: alert.to, label: "Storm" as const, tooltip: stormStrip(alert) })),
        ...calmPeriods.map(period => ({ ...period, label: "Calm" as const, tooltip: "Light wind expected." })),
    ];
    const strips = [...storms];
    for (const alert of alerts) {
        if (alert.kind !== "Front") continue;
        const visible = { from: Math.max(minute, alert.from), to: Math.min(minute + minutesPerDay, alert.to) };
        if (visible.to <= visible.from) continue;
        const fronts = remainingPeriods(visible, severePeriods).filter(period =>
            period.to - period.from >= 30 - 1e-8 || !severePeriods.some(severe =>
                Math.abs(period.to - severe.from) < 1e-8 || Math.abs(period.from - severe.to) < 1e-8)
        ).map(period => ({
            ...alert, ...period, ongoing: period.from === visible.from && alert.ongoing,
            beyondForecast: period.to === visible.to && (alert.beyondForecast || alert.to > visible.to),
            arrivalFrom: period.from === visible.from ? alert.arrivalFrom : null,
            arrivalTo: period.from === visible.from ? alert.arrivalTo : null,
        }));
        if (!fronts.length) continue;
        strips.push(fronts[0]);
        const label: WeatherPeriod["label"] = alert.windChange === "Stronger" ? "Strong wind" :
            alert.windChange === "Weaker" ? "Weak wind" : "Change";
        periods.push(...fronts.map(front => ({ from: front.from, to: front.to, label, tooltip: frontStrip(front) })));
    }
    return { strips, periods };
}

function chartPeriods(windows: WeatherPeriod[], minute: number): PlotPeriod[] {
    // Keep the 24%-wide labels inside the plot and give touching periods separate rows.
    const labelWidth = 24;
    const lanes: { to: number; center: number }[] = [];
    return windows.map(window => ({
        ...window,
        from: Math.max(0, 100 * (window.from - minute) / minutesPerDay),
        to: Math.min(100, 100 * (window.to - minute) / minutesPerDay),
    })).filter(window => window.to > window.from).map(window => ({
        ...window,
        center: Math.max(labelWidth / 2, Math.min(100 - labelWidth / 2, (window.from + window.to) / 2)),
    })).sort((a, b) => a.center - b.center).map(window => {
        let lane = lanes.findIndex(previous => window.center - previous.center >= labelWidth && window.from > previous.to);
        if (lane < 0) lane = lanes.length;
        lanes[lane] = window;
        return { ...window, lane };
    });
}

function batteryPercentAt(points: BatteryPoint[], minute: number): Reading {
    const index = points.findIndex(point => point.minute >= minute);
    if (index < 0) return null;
    const next = points[index];
    if (next.minute === minute) return next.percent;
    if (index === 0) return null;
    const previous = points[index - 1];
    return previous.percent + (next.percent - previous.percent) *
        (minute - previous.minute) / (next.minute - previous.minute);
}

const chartCauses: Record<string, string> = {
    "Wind speed": "Wind",
    "Wind shadow": "Shadow",
    "Storm stop": "Storm",
    "Storm limit": "Storm",
    "Low sun": "Sun",
    "Snow on panels": "Snow",
};

function Chart({ steps, now, uncertain, power, weather, offset, compact }: {
    steps: ForecastStep[]; now: CurrentConditions; uncertain: boolean; power: PowerForecast;
    weather: WeatherPeriod[]; offset: number; compact: boolean;
}) {
    const clock = useRef({ minute: now.minute, days: 0 });
    if (now.minute < clock.current.minute - minutesPerDay / 2) clock.current.days++;
    clock.current.minute = now.minute;
    const position = (minute: number) => 100 * (minute - now.exactMinute) / minutesPerDay;
    const visible = steps.filter(step => position(step.minute) > 0 && position(step.minute - 60) < 100);
    const switchedOff = (now.windOff || now.solarOff) &&
        (!now.ratedWind || now.windOff) && (!now.ratedSolar || now.solarOff);
    const scale = axisMaximum(visible.reduce((peak, step) => Math.max(peak, (step.wind ?? 0) + (step.solar ?? 0)), 0));
    const battery = power.battery ?? [];
    const hasBattery = battery.length > 0;
    // The line keeps half its width from the edges, so a full or empty battery stays visible.
    const line = battery.map(point => `${10 * position(point.minute + offset)},${Math.min(98.8, Math.max(1.2, 100 - point.percent))}`).join(" ");
    const periods = chartPeriods(weather, now.exactMinute);
    const laneCount = periods.reduce((count, period) => Math.max(count, period.lane + 1), 0);
    const ticks = visible.filter(step => step.minute % 360 === 0 && position(step.minute) > 13 && position(step.minute) < 87);
    const plotHeight = compact ? 150 : 180;
    const axisNumber = (value: number) => number(value, value % 1 ? 2 : 0).replace(/(\.\d)0$/, "$1");
    return (
        <section className={styles.chart} aria-label="24-hour power chart">
            <div className={styles.chartHeader}>
                <h2 className={styles.heading}>Next 24 hours</h2>
                <div className={styles.legend}>
                    {!!now.ratedWind && <span className={styles.legendItem}><i className={styles.windColumn} /><span>Wind</span></span>}
                    {!!now.ratedSolar && <span className={styles.legendItem}><i className={styles.solarColumn} /><span>Solar</span></span>}
                    {hasBattery && <span className={styles.legendItem}><i className={styles.batteryKey} /><span>Battery</span></span>}
                </div>
            </div>
            <div className={styles.plotUnits}>MW</div>
            <div className={styles.chartBody}>
                <div className={styles.periodLabels} style={{ height: `${laneCount * 15}rem` }}>
                    {periods.map((period, index) => (
                        <div key={index} className={styles.periodLabel} data-weather={period.label}
                            style={{ left: `${period.center}%`, bottom: `${period.lane * 15}rem` }}>
                            <Tooltip tooltip={<ForecastTooltip sentence={period.tooltip} />}><span>{period.label}</span></Tooltip>
                        </div>
                    ))}
                </div>
                <div className={styles.plot} style={{ height: `${plotHeight}rem` }}>
                    {periods.map((period, index) => (
                        <div key={index} className={styles.shade} data-weather={period.label}
                            style={{ left: `${period.from}%`, width: `${period.to - period.from}%` }} />
                    ))}
                    <div className={styles.gridMiddle} />
                    {!switchedOff && visible.map(step => {
                        const percent = batteryPercentAt(battery, step.minute - offset);
                        const title = forecastTime(step.minute);
                        const rows: TooltipRow[] = [
                            powerRow("Wind", step.wind), powerRow("Solar", step.solar),
                            ["Battery", percent ? percent < 1 ? "<1%" : `${number(percent)}%` : null],
                            ["Cause", step.cause ? chartCauses[step.cause] ?? step.cause : null],
                        ];
                        const description = [title, ...rows.flatMap(([label, amount]) => amount ? [`${label} ${amount}`] : [])].join(" · ");
                        const lead = Math.max(0, position(step.minute) / 100);
                        return (
                            <div className={styles.column} key={clock.current.days * minutesPerDay + step.minute}
                                style={{ left: `${position(step.minute - 60)}%`, width: `${100 / 24}%` }}>
                                <Tooltip tooltip={<ForecastTooltip title={title} rows={rows} />} direction="up">
                                    <div className={styles.columnContent} aria-label={description} style={{ opacity: uncertain ? 1 - 0.18 * lead : 1 }}>
                                        <div className={styles.solarColumn} style={{ height: `${100 * (step.solar ?? 0) / scale}%` }} />
                                        <div className={styles.windColumn} style={{ height: `${100 * (step.wind ?? 0) / scale}%` }} />
                                        {(step.wind == null || step.solar == null) && <span className={styles.missingPower}>{unknown}</span>}
                                    </div>
                                </Tooltip>
                            </div>
                        );
                    })}
                    {battery.length > 1 && (
                        <svg className={styles.batteryLine} viewBox="0 0 1000 100" preserveAspectRatio="none" aria-hidden="true">
                            <polyline points={line} fill="none" stroke={batteryColor} strokeWidth="1.6" strokeLinejoin="round" />
                        </svg>
                    )}
                    {switchedOff && <div className={styles.chartMessage}>Wind and solar plants are switched off</div>}
                </div>
                {[100, 50, 0].map(percent => (
                    <div key={percent} className={styles.axisRow} style={{ bottom: `${17 + plotHeight * percent / 100}rem` }}>
                        <span>{axisNumber(scale * percent / 100)}</span>
                        {hasBattery && <span className={styles.batteryPercent}>{percent}%</span>}
                    </div>
                ))}
                <div className={styles.clockAxis}>
                    <span className={styles.clockStart}>{localClock(now.minute)}</span>
                    {ticks.map(step => <span key={step.minute} style={{ left: `${position(step.minute)}%` }}>
                        {localClock(step.minute)}
                    </span>)}
                    <span className={styles.clockEnd}>{localClock(now.minute)}</span>
                </div>
            </div>
        </section>
    );
}

interface DetailRow {
    id: number | string;
    subrow?: boolean;
    cells: ReactNode[];
}

function DetailTable({ label, headings, widths, rows, className }: {
    label: string;
    headings: string[];
    widths: number[];
    rows: DetailRow[];
    className?: string;
}) {
    return (
        <div className={className ? `${styles.detailTable} ${className}` : styles.detailTable} role="table" aria-label={label}>
            <div className={`${styles.detailRow} ${styles.detailHeader}`} role="row">
                {headings.map((heading, i) => <div key={heading} role="columnheader" style={{ width: `${widths[i]}%` }}>{heading}</div>)}
            </div>
            {rows.map(row => (
                <div key={row.id} className={row.subrow ? `${styles.detailRow} ${styles.detailSubrow}` : styles.detailRow} role="row">
                    {row.cells.map((cell, i) => <div key={i} role="cell" style={{ width: `${widths[i]}%` }}>{cell}</div>)}
                </div>
            ))}
        </div>
    );
}

function turbineMegawatts(value: Reading): string {
    return number(value, value != null && value >= 100 ? 0 : 1);
}

function Turbines({ models }: { models: TurbineModel[] }) {
    if (models.length === 0) return null;
    const rows: DetailRow[] = [];
    for (const model of models) {
        rows.push({
            id: model.id,
            cells: [
                model.name,
                model.count,
                model.height == null ? unknown : `${number(model.height)} m`,
                `${turbineMegawatts(model.now)} / ${turbineMegawatts(model.rated)}`,
                model.status === "Switched off" ? "-" :
                    model.low == null || model.high == null ? unknown : `${turbineMegawatts(model.low)}–${turbineMegawatts(model.high)}`,
                <span className={model.status === "Storm stopped" ? styles.calmLabel : undefined}>{model.status}</span>,
            ],
        });
        if (model.solarCount) {
            rows.push({ id: `${model.id}-solar`, subrow: true, cells: ["Solar panels", model.solarCount, null,
                `${turbineMegawatts(model.solarNow ?? null)} / ${turbineMegawatts(model.solarRated ?? null)}`, null, null] });
        }
    }
    return (
        <section className={styles.section}>
            <h2 className={styles.heading}>Turbine list</h2>
            <DetailTable label="Turbine list" headings={["Model", "No.", "Height", "Now / rated (MW)", "24 h range (MW)", "Status"]}
                className={styles.turbineTable} widths={[28, 7, 10, 21, 18, 16]} rows={rows} />
        </section>
    );
}

function WindAtTurbineHeight({ prevailing, rows, built }: { prevailing: Forecast["prevailing"]; rows: TurbineHeight[]; built: boolean }) {
    return (
        <section className={styles.section}>
            <h2 className={styles.heading}>{built ? "Wind at your turbines" : "Wind by height"}</h2>
            {rows.length > 0 && <DetailTable label="Wind by height" headings={["Height", "Now", "24 h range", "Rated power"]}
                widths={[20, 25, 30, 25]} rows={rows.map(row => ({
                    id: row.id,
                    cells: [
                        <Tooltip tooltip={<ForecastTooltip title={row.name} />}><span>{row.height == null ? unknown : `${number(row.height)} m`}</span></Tooltip>,
                        row.now == null ? unknown : `${number(row.now)} km/h`,
                        row.low == null || row.high == null ? unknown : `${number(row.low)}–${number(row.high)} km/h`,
                        row.ratedShare == null ? unknown : `${number(row.ratedShare)}%`,
                    ],
                }))} />}
            <div className={styles.prevailing}>
                <span>Prevailing wind this month</span>
                <span><strong>{prevailing?.speed == null ? unknown : `${number(prevailing.speed)} km/h`}</strong></span>
                <WindHeading value={prevailing?.heading ?? null} />
            </div>
        </section>
    );
}

function Details({ forecast, fee, importPrice, open }: {
    forecast: Partial<Forecast>; fee: number; importPrice: number; open: boolean;
}) {
    const { runMinute, nextRunMinute, now } = forecast;
    const nextDay = runMinute != null && nextRunMinute != null &&
        nextRunMinute < runMinute && (now?.minute ?? 0) >= runMinute;
    return (
        <>
            <Button className={styles.details} variant="flat" focusKey="dynamicWindSolar.details" onSelect={toggleDetails} aria-expanded={open}>
                <span>Details</span><span className={open ? styles.expanded : undefined}><Icon name="chevron" /></span>
            </Button>
            {open && (
                <div className={styles.detailBody}>
                    <MoneyByModel money={forecast.money} fee={fee} imported={forecast.now?.city?.import ?? 0}
                        importPrice={importPrice} />
                    <Turbines models={forecast.models ?? []} />
                    <WindAtTurbineHeight prevailing={forecast.prevailing} rows={forecast.turbineHeights ?? []}
                        built={(forecast.models ?? []).some(model => model.count > 0)} />
                    {runMinute != null && nextRunMinute != null && (
                        <section className={styles.section}>
                            <h2 className={styles.heading}>Forecast timing</h2>
                            <div className={styles.secondary}>
                                {`Updated ${localClock(runMinute)} · Next update ${stripTime(nextRunMinute +
                                    (nextDay ? minutesPerDay : 0))}${forecast.uncertain ? " · Less certain later" : ""}`}
                            </div>
                        </section>
                    )}
                </div>
            )}
        </>
    );
}

function AddOns({ entries, open }: { entries: AddOn[]; open: boolean }) {
    return (
        <section>
            <Button className={styles.details} variant="flat" focusKey="dynamicWindSolar.addOns" sounds={null}
                onSelect={toggleAddOns} aria-expanded={open}>
                <span>Add-ons</span><span className={open ? styles.expanded : undefined}><Icon name="chevron" /></span>
            </Button>
            {open && entries.map(entry => {
                const image = `./${entry.image}`;
                return (
                    <div className={`${styles.section} ${styles.addOnRow}`} key={entry.id}>
                        {addOnImages.keys().includes(image) && <img className={styles.addOnImage} src={addOnImages(image)} alt="" />}
                        <div className={styles.addOnCopy}>
                            <strong>{entry.name}</strong>
                            <div className={styles.secondary}>{entry.description}</div>
                        </div>
                        {entry.installed ?
                            <span className={styles.secondary}>Installed</span> :
                            <Button className={styles.addOnButton} variant="flat" sounds={null}
                                onSelect={() => getAddOn(entry.id)}>Get it</Button>}
                    </div>
                );
            })}
        </section>
    );
}

export function ForecastControl() {
    const json = useValue(forecastBinding);
    const powerJson = useValue(powerForecastBinding);
    const open = useValue(openBinding);
    const detailsOpen = useValue(detailsBinding);
    const addOnsJson = useValue(addOnsBinding);
    const addOnsOpen = useValue(addOnsOpenBinding);
    const addOns = useMemo(() => parseForecast<{ entries: AddOn[] }>(addOnsJson).entries, [addOnsJson]);
    const fee = useValue(feeBinding);
    const importPrice = useValue(importPriceBinding);
    const exportPrice = useValue(exportPriceBinding);
    const smartWarnings = useValue(smartWarningsBinding);
    const smartBadge = useValue(smartBadgeBinding) && smartWarnings;
    const [noticeTitle, noticeText] = useValue(noticeBinding).split("\n");
    const forecast = useMemo(() => parseForecast<Forecast>(json), [json]);
    const power = useMemo(() => parseForecast<PowerForecast>(powerJson), [powerJson]);
    const badge = smartBadge || forecast.badge;
    const now = forecast.now;
    const minute = now?.exactMinute ?? forecast.exactMinute ?? 0;
    const offset = power.sampleMinute == null ? 0 : minutesPerDay * Math.round((minute - power.sampleMinute) / minutesPerDay);
    const weather = forecastWeather(forecast.alerts ?? [], power, minute, offset);
    const rows = alertRows(weather.strips, smartBadge ? power.smartAlerts ?? [] : [], smartWarnings, now?.city?.missing ?? 0);
    const control = useRef<HTMLDivElement>(null);
    const lowerEdge = useRef<HTMLDivElement>(null);
    const headerContent = useRef<HTMLDivElement>(null);
    const scroll = useRef<HTMLDivElement>(null);
    const [height, setHeight] = useState<{ panel: number; scroll: number }>();
    useLayoutEffect(() => {
        const anchor = control.current;
        const edge = lowerEdge.current;
        const panel = anchor?.querySelector(`.${styles.panel}`);
        const body = scroll.current;
        const heading = headerContent.current;
        if (!anchor || !edge || !panel || !body) return;
        const update = () => {
            const bottom = edge.getBoundingClientRect().top;
            const panelHeight = Math.max(0, bottom - panel.getBoundingClientRect().top);
            const scrollHeight = Math.max(0, bottom - body.getBoundingClientRect().top - (panel.clientTop || 0));
            setHeight(previous => previous?.panel === panelHeight && previous.scroll === scrollHeight ?
                previous : { panel: panelHeight, scroll: scrollHeight });
        };
        update();
        const observer = typeof ResizeObserver === "undefined" ? undefined : new ResizeObserver(update);
        observer?.observe(anchor);
        if (heading) observer?.observe(heading);
        window.addEventListener("resize", update);
        return () => {
            observer?.disconnect();
            window.removeEventListener("resize", update);
        };
    }, [open]);
    const warningTooltip = smartWarnings ? "Smart warnings: on" : "Smart warnings: off";
    const header = (
        <div className={styles.panelTitle} ref={headerContent}>
            <Icon name="wind" color={windColor} /><span className={styles.titleText}>{title}</span>
            <Button className={styles.warningButton} variant="flat" focusKey="dynamicWindSolar.smartWarnings"
                selected={smartWarnings} sounds={null}
                onSelect={toggleSmartWarnings} aria-pressed={smartWarnings} aria-label={warningTooltip}
                tooltipLabel={<ForecastTooltip title={warningTooltip} />}>
                <svg className={styles.icon} viewBox="0 0 24 24" fill="none"
                    stroke={smartWarnings ? "#ffffff" : mutedColor} strokeWidth="1.8"
                    strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
                    <path d="M5 17h14l-2-3V9a5 5 0 0 0-10 0v5zM10 20a2 2 0 0 0 4 0" />
                    {!smartWarnings && <path d="M3 3l18 18" />}
                </svg>
            </Button>
            {now && <span className={styles.now}>Now {localClock(now.minute)}</span>}
        </div>
    );
    return (
        <div className={styles.control} ref={control}>
            <Button className={styles.button} variant="floating" selected={open} onSelect={togglePanel}
                tooltipLabel={<ForecastTooltip title={title} sentence={rows[0]?.text} />} aria-label={title} aria-expanded={open}>
                <Icon name="wind" />
                {badge && <span className={styles.badge} aria-hidden="true">!</span>}
            </Button>
            <div className={styles.iconMessages}>
                {noticeTitle && (
                    <div className={styles.notice} role="status" onClick={dismissNotice}>
                        <div className={styles.noticeTitle}>{noticeTitle}</div>
                        <div>{noticeText}</div>
                    </div>
                )}
                <WindMapPlacementLegend />
            </div>
            {open && <>
                <div ref={lowerEdge} className={styles.panelLowerEdge} />
                <Panel className={styles.panel} contentClassName={styles.content} header={header} style={{ maxHeight: height?.panel }}
                    draggable={false} onClose={togglePanel} aria-label={title}>
                    <Scrollable ref={scroll} vertical horizontal={false} className={styles.scroll} style={{ maxHeight: height?.scroll }}>
                        {now == null ? (
                            <div className={styles.section} role="status">Reading city power and weather…</div>
                        ) : (
                            <>
                                <CurrentPower now={now} power={power}
                                    steps={forecast.chart ?? []} importPrice={importPrice} exportPrice={exportPrice} />
                                <AlertList rows={rows} />
                                {forecast.empty ? (
                                    <div className={styles.section}>
                                        <p>Build a wind turbine or solar plant to see the forecast.</p>
                                        <WindReading now={now} />
                                    </div>
                                ) : (
                                    <>
                                        <Chart steps={forecast.chart ?? []} now={now} uncertain={forecast.uncertain === true}
                                            power={power} weather={weather.periods} offset={offset} compact={rows.length >= 3} />
                                        {forecast.money && <MoneyResult money={forecast.money} fee={fee} />}
                                    </>
                                )}
                                {(!forecast.empty || (now.city?.import ?? 0) > 0) &&
                                    <Details forecast={forecast} fee={fee} importPrice={importPrice} open={detailsOpen} />}
                            </>
                        )}
                        {Array.isArray(addOns) && addOns.length > 0 && <AddOns entries={addOns} open={addOnsOpen} />}
                    </Scrollable>
                </Panel>
            </>}
        </div>
    );
}
