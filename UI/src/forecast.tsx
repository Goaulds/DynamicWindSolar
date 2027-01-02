import { ReactNode, useLayoutEffect, useMemo, useRef, useState } from "react";
import { bindTrigger, bindTriggerWithArgs, bindValue, useValue } from "cs2/api";
import { time } from "cs2/bindings";
import { Localized } from "cs2/l10n";
import type { LocElementType, Unit } from "cs2/l10n";
import { nonzero, powerAmount, signedPercent, usePowerText as useForecastText } from "./power-row";
import { screenDiaryBuild, screenPanelKey, useClosedScreenPanel, useScreenPanelText, useScreenText, useScreenTip } from "./screen-diary";
import { forecastDay, forecastTime, minutesPerDay, useClock } from "./clock";
import { Button, Panel, Scrollable, Tooltip } from "cs2/ui";
import styles from "./forecast.module.css";
import { WindMapPlacementLegend } from "./wind-map";
import { useUnits } from "./units";

declare const require: {
    context(directory: string, recursive: boolean, pattern: RegExp): {
        (path: string): string;
        keys(): string[];
    };
};
const addOnImages = require.context(".", false, /\.png$/);

type Reading = number | null;
type Compass = "N" | "NE" | "E" | "SE" | "S" | "SW" | "W" | "NW";
type WasteCause = "bottleneck" | "export" | "unconnected" | "unknown";

type OutputCause = "Switched off" | "Disconnected" | "Wind speed" | "Wind shadow" | "Storm" |
    "Night" | "Sun angle" | "Clouds" | "Snow on panels" |
    "Shared storm limit" | "Live reading adjustment";

interface OutputStage {
    name: OutputCause;
    percent: number;
    share: number;
    count?: number;
}

interface CityPowerReading {
    consumption: number;
    production: Reading;
    missing?: Reading;
}

interface CityTradeReading {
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
    windFrom?: Compass | null;
    wind: Reading;
    solar: Reading;
    ratedWind: Reading;
    ratedSolar: Reading;
    maxWind: Reading;
    maxSolar: Reading;
    daylightHours: Reading;
    sunrise: Reading;
    sunset: Reading;
    nextSunrise: Reading;
    night: boolean;
    windScale?: WindScaleReading;
    possibleSolar: Reading;
    windOff: boolean;
    solarOff: boolean;
    windReasons?: OutputStage[];
    solarReasons?: OutputStage[];
    stoppedTurbines: number;
    totalTurbines: number;
}

interface WindScaleReading {
    current: Reading;
    usualOutput?: Reading;
    pending?: boolean;
    good: Reading;
    stop: Reading;
}

interface ForecastStep {
    minute: number;
    wind: Reading;
    solar: Reading;
    production?: Reading;
    demand?: Reading;
    demandCurrent?: boolean;
    cause?: string;
}

interface WeatherNotice extends SmartAlert {
    arrivalFrom?: number;
    arrivalTo?: number;
    peakStopped?: number;
    totalTurbines?: number;
    models?: { name: string; count: number }[];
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

type AlertRow = SmartAlert & { weather?: WeatherNotice };

interface TurbineModel {
    id: number;
    name: string;
    count: number;
    height: Reading;
    now: Reading;
    maxWind: Reading;
    low: Reading;
    high: Reading;
    status: "Running" | "Throttled" | "Storm stopped" | "Unavailable" | "Switched off" | "Disconnected" | "Mixed";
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

interface ForecastPrices {
    fee: Reading;
    feePerMegawatt: Reading;
    importPerMegawatt: Reading;
    exportPerMegawatt: Reading;
}

interface Forecast {
    exactMinute?: number;
    badge?: boolean;
    empty?: boolean;
    capacityPending?: boolean;
    runMinute?: Reading;
    nextRunMinute?: Reading;
    uncertain?: boolean;
    now?: CurrentConditions | null;
    money?: MoneyForecast;
    prices?: ForecastPrices;
    trade?: CityTradeReading;
    prevailing?: { speed: Reading; heading: Reading; windFrom?: Compass | null } | null;
    turbineHeights?: TurbineHeight[];
    chart?: ForecastStep[];
    weatherNotice?: WeatherNotice;
    bands?: WeatherPeriod[];
    models?: TurbineModel[];
}

interface Period {
    from: number;
    to: number;
}

interface BatteryReading {
    charge: number;
    capacity: number;
    charging: Reading;
    discharging: Reading;
    maxPower: number;
    count: number;
    switchedOff: number;
    minimumPercent?: Reading;
    mayDeplete?: boolean;
}

interface PowerForecast {
    city?: CityPowerReading;
    wasted?: number;
    wasteCause?: WasteCause;
    sampleMinute?: number;
    smartAlerts?: SmartAlert[];
    battery?: BatteryPoint[];
    batteryNow?: BatteryReading;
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
const forecastClockTextBinding = bindValue<string>(group, "forecastClockText", "{}");
const dismissNotice = bindTrigger(group, "dismissNotice");
const detailsBinding = bindValue<boolean>(group, "forecastDetailsOpen", false);
const toggleDetails = bindTrigger(group, "toggleForecastDetails");
const addOnsBinding = bindValue<string>(group, "addOns", "");
const addOnsOpenBinding = bindValue<boolean>(group, "addOnsOpen", false);
const toggleAddOns = bindTrigger(group, "toggleAddOns");
const getAddOn = bindTriggerWithArgs<[string]>(group, "getAddOn");
const currencySymbol = "¢";
const unknown = "-";

const windColor = "#70d6f1";
const batteryColor = "#b5f484";
const demandColor = "#edf4f9";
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

// The game does not export these enums at runtime.
const gameNumber = "Game.UI.Localization.LocalizedNumber" as LocElementType.Number;
const moneyUnit = "money" as Unit.Money;

function roundSigned(value: number): number {
    return value < 0 ? -Math.round(-value) : Math.round(value);
}

function moneyAmount(value: Reading, signed = false): string {
    if (value == null) return unknown;
    const rounded = roundSigned(value);
    const sign = rounded < 0 ? "−" : signed ? "+" : "";
    return `${sign}${currencySymbol}${String(Math.abs(rounded)).replace(/\B(?=(\d{3})+$)/g, ",")}`;
}

function cityValue(money: MoneyValues, fee: Reading): Reading {
    return money.billableUnits === 0 ? 0 : fee == null || money.billableUnits == null ? null : money.billableUnits * fee;
}

function resultValue(money: MoneyValues, fee: Reading): Reading {
    const city = cityValue(money, fee);
    return city == null || money.exportValue == null ? null : city + money.exportValue - money.upkeep;
}

function roundMoney(value: Reading): Reading {
    return value == null ? null : roundSigned(value);
}

function Balance({ result }: { result: Reading }) {
    return <strong><MoneyAmount value={result} signed /></strong>;
}

function MoneyAmount({ value, signed = false }: { value: Reading; signed?: boolean }) {
    const color = value == null || roundSigned(value) === 0 ? undefined : value < 0 ? styles.loss : styles.surplus;
    return <span className={color}>{moneyAmount(value, signed && value != null && value > 0)}</span>;
}

type TooltipRow = [name: string, value: string | null];

function ForecastTooltip({ title, rows = [], sentence, screenTip = "" }: {
    title?: string; rows?: TooltipRow[]; sentence?: string; screenTip?: string;
}) {
    const tip = useRef<HTMLDivElement>(null);
    useScreenTip(tip, "chartHour", screenTip);
    return <div className={styles.tooltip} ref={tip}>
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

function nextHourRow(value: Reading, text: ForecastText): TooltipRow {
    return [text("NextHour"), value == null ? null : powerAmount(value)];
}

function MoneyResult({ money, fee }: { money: MoneyForecast; fee: Reading }) {
    const text = useForecastText();
    const amounts = roundedMoney(money, fee);
    const result = amounts.result;
    const rows: TooltipRow[] = [
        [text("SoldInCity"), amounts.city ? moneyAmount(amounts.city, true) : null],
        [text("Exported"), amounts.export ? moneyAmount(amounts.export, true) : null],
        [text("Upkeep"), amounts.upkeep ? moneyAmount(-amounts.upkeep) : null],
        [text("Result"), result == null ? null : moneyAmount(result, result > 0) + text("PerMonth")],
    ];
    return (
        <section className={styles.money}>
            <Tooltip tooltip={<ForecastTooltip rows={rows} />} disabled={!rows.some(([, value]) => value)}>
                <div className={styles.moneyResult}>
                    <h2 className={styles.heading}>{text("ResultNow")}</h2>
                    <strong className={result == null || result === 0 ? undefined : result > 0 ? styles.surplus : styles.loss}>
                        {result == null ? unknown : <Localized value={{ __Type: gameNumber, value: result, signed: result > 0, unit: moneyUnit }} />}
                    </strong>
                </div>
            </Tooltip>
        </section>
    );
}

function roundedMoney(row: MoneyValues, fee: Reading) {
    return {
        city: roundMoney(cityValue(row, fee)),
        export: roundMoney(row.exportValue),
        upkeep: roundSigned(row.upkeep),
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

function moneyPartTooltip(text: ReturnType<typeof useForecastText>, result: Reading, installed: number, panels = false): ReactNode {
    const perMW = result == null || installed <= 0 ? 0 : result / installed;
    const title = roundSigned(perMW) ? text("PerInstalledMW").replace("{MONEY}", moneyAmount(perMW)) : undefined;
    return title || panels ? <ForecastTooltip title={title} sentence={panels ? text("PanelsNeedTurbine") : undefined} /> : null;
}

function MoneyByModel({ money, fee, imported, importPrice }: {
    money?: MoneyForecast; fee: Reading; imported: number; importPrice: Reading;
}) {
    const text = useForecastText();
    if (!money && imported <= 0) return null;
    const rows: DetailRow[] = [];
    for (const model of money?.models ?? []) {
        const total = roundedMoney(model, fee);
        rows.push({ id: model.id, cells: [model.name, model.count,
            ...moneyCells(model, total, moneyPartTooltip(text, resultValue(model, fee), model.installed ?? 0))] });
        if (model.wind && model.solar) {
            const solar = roundedMoney(model.solar, fee);
            const wind = roundedMoney(model.wind, fee);
            // Give the rounding remainder to wind so the displayed rows add up in every column.
            if (total.city != null && solar.city != null) wind.city = total.city - solar.city;
            if (total.export != null && solar.export != null) wind.export = total.export - solar.export;
            wind.upkeep = total.upkeep - solar.upkeep;
            if (total.result != null && solar.result != null) wind.result = total.result - solar.result;
            rows.push(
                { id: `${model.id}-wind`, subrow: true, cells: [text("Wind"), model.wind.count,
                    ...moneyCells(model.wind, wind, moneyPartTooltip(text, resultValue(model.wind, fee), model.wind.installed))] },
                { id: `${model.id}-solar`, subrow: true, cells: [text("SolarPanels"), model.solar.count,
                    ...moneyCells(model.solar, solar, moneyPartTooltip(text, resultValue(model.solar, fee), model.solar.installed, true))] },
            );
        }
    }
    if (money && money.models.length > 1) {
        const count = money.models.reduce((sum, row) => sum + row.count, 0);
        const installed = money.models.reduce((sum, row) => sum + (row.installed ?? 0), 0);
        rows.push({ id: -1, cells: [text("Total"), count,
            ...moneyCells(money, roundedMoney(money, fee), moneyPartTooltip(text, resultValue(money, fee), installed))] });
    }
    return (
        <section className={`${styles.section} ${styles.moneyDetails}`}>
            <h2 className={styles.heading}>{text("MoneyByModel")}</h2>
            {money && <DetailTable label={text("MoneyByModel")} headings={["Model", "Number", "ServiceFee", "Export", "Upkeep", "Result"].map(text)}
                widths={[22, 7, 18, 17, 17, 19]} rows={rows} />}
            {imported > 0 && <div className={styles.cityImport}>
                <TradeAmount label={text("CityImport")} flow={imported} price={importPrice} importing />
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

type ForecastText = ReturnType<typeof useForecastText>;
type Clock = ReturnType<typeof useClock>["full"];

function stripTime(minute: number, text: ForecastText, clock: Clock): string {
    return minute < minutesPerDay ? clock(minute) : `${forecastDay(minute, text).toLowerCase()} ${clock(minute)}`;
}

function stripRange(from: number, to: number | null, text: ForecastText, clock: Clock): string {
    const start = stripTime(from, text, clock);
    if (to == null) return start;
    const end = Math.floor(from / minutesPerDay) === Math.floor(to / minutesPerDay) ? clock(to) : stripTime(to, text, clock);
    return `${start}-${end}`;
}


function WindHeading({ value, from }: { value: Reading; from?: Compass | null }) {
    const text = useForecastText();
    const heading = value == null ? null : ((value % 360) + 360) % 360;
    const direction = heading == null || !from ? text("DirectionUnknown") :
        text("WindFrom").replace("{DIRECTION}", from).replace("{DEGREES}", number(Math.round(heading + 180) % 360));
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
    const units = useUnits(unknown);
    return (
        <span className={styles.windReading}>
            <span>{units.speed(now.speed)}</span>
            <WindHeading value={now.heading} from={now.windFrom} />
            {now.windFrom && <span>{` ${now.windFrom}`}</span>}
        </span>
    );
}

const outputStageKeys: Record<OutputCause, string> = {
    "Switched off": "SwitchedOff",
    "Disconnected": "Disconnected",
    "Wind speed": "WindSpeed",
    "Wind shadow": "WindShadow",
    "Storm": "Storm",
    "Night": "Night",
    "Sun angle": "LowSun",
    "Clouds": "Clouds",
    "Snow on panels": "SnowOnPanels",
    "Shared storm limit": "SharedStormLimit",
    "Live reading adjustment": "LiveReadingAdjustment",
};

const causeIcons: Record<OutputCause, keyof typeof iconShapes> = {
    "Switched off": "switch",
    "Disconnected": "plug",
    "Wind speed": "wind",
    "Wind shadow": "shadow",
    "Storm": "storm",
    "Night": "night",
    "Sun angle": "solar",
    "Clouds": "cloud",
    "Snow on panels": "snow",
    "Shared storm limit": "storm",
    "Live reading adjustment": "efficiency",
};

function outputStatus(stage: OutputStage): boolean {
    return stage.name === "Switched off" || stage.name === "Disconnected";
}

function reasonParts(stages: OutputStage[], value: Reading, capacity: Reading, text: ForecastText, limit = 3): ReactNode[] {
    const maximum = capacity ?? 0;
    const reading = value ?? maximum;
    const belowMaximum = maximum > 0 && reading < maximum;
    const windSpeedLoss = belowMaximum
        ? stages.find(stage => stage.name === "Wind speed" && stage.percent < 0 && nonzero(stage.percent)) : undefined;
    const statuses = stages.filter(outputStatus).slice(0, windSpeedLoss ? limit - 1 : limit);
    const slots = limit - statuses.length;
    const losses = belowMaximum && (windSpeedLoss || reading < 0.99 * maximum) ? stages.filter(stage => stage === windSpeedLoss ||
        (stage.share >= 0.005 && stage.name !== "Wind speed" && stage.name !== "Live reading adjustment" && nonzero(stage.percent)))
        .sort((a, b) => b.share - a.share) : [];
    const reasons = losses.slice(0, slots);
    if (windSpeedLoss && !reasons.includes(windSpeedLoss)) reasons[slots - 1] = windSpeedLoss;
    return [...statuses, ...reasons.filter((stage, index) =>
        stage === windSpeedLoss || index < slots - 1 || stage.percent <= -5)]
        .map(stage => {
            const label = stage.name === "Switched off" && stage.count
                ? text("SomeSwitchedOff").replace("{COUNT}", String(stage.count))
                : text(outputStageKeys[stage.name]);
            const reason = stage.name === "Night" || outputStatus(stage) ? label :
                `${label} ${signedPercent(stage.percent).replace("-", "−")}`;
            return <span key={stage.name} className={styles.cause}><Icon name={causeIcons[stage.name]} /><span>{reason}</span></span>;
        });
}

function GaugeNotes({ parts, noteRef, inline, left }: {
    parts: ReactNode[]; noteRef: React.RefObject<HTMLDivElement>; inline: boolean; left?: number;
}) {
    return <div className={styles.gaugeNotes} data-inline={inline}
        style={inline && left != null ? { left: `${left}%` } : undefined}>
        <div ref={noteRef} className={styles.noteContent}>
            {parts.map((part, index) => (
                <span key={index} className={styles.notePart}>
                    {index > 0 && <span className={styles.noteSeparator}> · </span>}{part}
                </span>
            ))}
        </div>
    </div>;
}

function outputLosses(stages: OutputStage[], value: number, capacity: number, text: ForecastText): TooltipRow[] {
    if (value >= capacity) return [];
    const losses: TooltipRow[] = [];
    for (const stage of stages) {
        const mw = stage.share * capacity;
        if (Math.abs(mw) < 0.005) continue;
        const digits = stage.name === "Wind speed" ? 1 : 0;
        const showPercent = (stage.name === "Wind speed" || stage.name === "Wind shadow") && nonzero(stage.percent, digits);
        const power = (mw > 0 ? "-" : "+") + powerAmount(Math.abs(mw));
        const percent = showPercent ? signedPercent(Number(stage.percent.toFixed(digits)), 1) : "";
        losses.push([text(outputStageKeys[stage.name]), [power, percent].filter(Boolean).join(" · ")]);
    }
    return losses;
}

function outputTooltip(stages: OutputStage[], value: Reading, capacity: Reading, next: Reading, text: ForecastText,
    clock: Clock, solar?: CurrentConditions) {
    if (value == null || capacity == null) return <ForecastTooltip sentence={text("ReadingUnavailable")} />;
    const daylight = solar?.sunrise != null && solar.sunset != null
        ? `${clock(solar.sunrise)} - ${clock(solar.sunset)}` : solar?.daylightHours === 24 ? text("AllDay") : null;
    const daylightRow: TooltipRow = solar?.night && solar.nextSunrise != null
        ? [text("Sunrise"), clock(solar.nextSunrise)] : [text("Daylight"), daylight];
    return <ForecastTooltip title={`${powerAmount(value)} / ${powerAmount(capacity)}`}
        rows={[...outputLosses(stages, value, capacity, text), nextHourRow(next, text), daylightRow]}
        sentence={stages.filter(outputStatus).map(stage => text(outputStageKeys[stage.name])).join(" · ")} />;
}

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
    return <span className={flow ? styles.flowIndicator : styles.powerIndicator} data-power-tone={tone}
        data-paused={paused} aria-hidden="true">
        {Array.from({ length: count }, (_, index) => <Icon key={index} name={name} outline={flow} />)}
    </span>;
}

export function windTrackPosition(outputPercent: number): number {
    const share = Math.min(100, Math.max(0, outputPercent));
    return share <= 25 ? 2 * share : 50 + (share - 25) * 2 / 3;
}

export function usualWindLayout(position: number, width: number, labelWidth: number,
    minWidth: number, maxWidth: number, notesWidth: number, gap: number) {
    if (width <= 0) return { labelLeft: position, noteLeft: undefined };

    const start = minWidth + gap;
    const end = width - maxWidth - gap;
    const half = labelWidth / 2;
    const labelCenter = Math.min(end - half, Math.max(start + half, width * position / 100));
    const fitNotes = (from: number, to: number) => notesWidth > 0 && to - from >= notesWidth
        ? Math.min(to - notesWidth / 2, Math.max(from + notesWidth / 2, width / 2)) : undefined;
    const before = fitNotes(start, labelCenter - half - gap);
    const after = fitNotes(labelCenter + half + gap, end);
    const noteCenter = before == null ? after : after == null ? before :
        Math.abs(width / 2 - before) <= Math.abs(after - width / 2) ? before : after;
    return { labelLeft: 100 * labelCenter / width, noteLeft: noteCenter == null ? undefined : 100 * noteCenter / width };
}

function useGaugeSize(current: string, capacity: string, visible: boolean, notes?: ReactNode[],
    usualPosition?: number, usualText?: string) {
    const track = useRef<HTMLDivElement>(null);
    const label = useRef<HTMLElement>(null);
    const limits = useRef<HTMLDivElement>(null);
    const note = useRef<HTMLDivElement>(null);
    const usual = useRef<HTMLSpanElement>(null);
    const [size, setSize] = useState({
        trackWidth: 0, trackHeight: 0, labelWidth: 0, inlineNote: false,
        usualLeft: undefined as number | undefined, noteLeft: undefined as number | undefined,
    });
    useLayoutEffect(() => {
        const bar = track.current;
        const text = label.current;
        const noteContent = note.current;
        const usualLabel = usual.current;
        const noteParts = Array.from(noteContent?.children ?? []);
        const [min, max] = Array.from(limits.current?.children ?? []);
        if (!bar || !text) return;
        const update = () => {
            const { width: trackWidth, height: trackHeight } = bar.getBoundingClientRect();
            const labelWidth = text.getBoundingClientRect().width;
            const minWidth = min?.getBoundingClientRect().width ?? 0;
            const maxWidth = max?.getBoundingClientRect().width ?? 0;
            const notesWidth = noteParts.reduce((width, part) => width + part.getBoundingClientRect().width, 0);
            const layout = usualLabel && usualPosition != null ? usualWindLayout(usualPosition, trackWidth,
                usualLabel.getBoundingClientRect().width, minWidth, maxWidth, notesWidth, 8 * trackHeight / 12) : undefined;
            const inlineNote = layout ? layout.noteLeft != null : !!(noteContent && min && max &&
                notesWidth + 2 * Math.max(minWidth, maxWidth) + trackHeight <= trackWidth);
            const usualLeft = layout?.labelLeft;
            const noteLeft = layout?.noteLeft;
            setSize(previous => previous.trackWidth === trackWidth && previous.trackHeight === trackHeight &&
                previous.labelWidth === labelWidth && previous.inlineNote === inlineNote &&
                previous.usualLeft === usualLeft && previous.noteLeft === noteLeft
                ? previous : { trackWidth, trackHeight, labelWidth, inlineNote, usualLeft, noteLeft });
        };
        update();
        const observer = typeof ResizeObserver === "undefined" ? undefined : new ResizeObserver(update);
        observer?.observe(bar);
        observer?.observe(text);
        if (noteContent) observer?.observe(noteContent);
        if (usualLabel) observer?.observe(usualLabel);
        for (const part of noteParts) observer?.observe(part);
        if (min) observer?.observe(min);
        if (max) observer?.observe(max);
        window.addEventListener("resize", update);
        return () => {
            observer?.disconnect();
            window.removeEventListener("resize", update);
        };
    }, [current, capacity, visible, notes, usualPosition, usualText]);
    return { track, label, limits, note, usual, ...size };
}

function Gauge({ kind, label, value, capacity, unit = "MW", off = false, installed = false, notes, detail, tooltip,
    next, battery, paused, stormStop, usual }: {
    kind: "wind" | "solar" | "battery";
    label: string;
    value: Reading;
    capacity: Reading;
    unit?: "MW" | "MWh";
    off?: boolean;
    installed?: boolean;
    notes?: ReactNode[];
    detail?: ReactNode;
    tooltip: ReactNode;
    next?: Reading;
    battery?: BatteryReading;
    paused?: boolean;
    stormStop?: boolean;
    usual?: { output?: number; text: string };
}) {
    const outputPercent = capacity ? 100 * (value ?? 0) / capacity : 0;
    const position = kind === "wind" ? windTrackPosition(outputPercent) : Math.min(100, Math.max(0, outputPercent));
    const current = powerAmount(value, unit);
    const visible = installed || (capacity != null && capacity > 0);
    const maximum = powerAmount(capacity, unit);
    const hasNotes = !!notes?.length;
    const usualLabel = kind === "wind" && !off && capacity ? usual : undefined;
    const usualPosition = usualLabel?.output != null && capacity
        ? windTrackPosition(100 * usualLabel.output / capacity) : undefined;
    const usualLabelPosition = usualLabel ? usualPosition ?? 50 : undefined;
    const size = useGaugeSize(current, maximum, visible, notes, usualLabelPosition, usualLabel?.text);
    const rem = size.trackHeight ? size.trackHeight / 12 : 1;
    const trackWidth = size.trackWidth || 370;
    const pointerInset = Math.min(50, 6 * rem / trackWidth * 100);
    const pointerPosition = Math.min(100 - pointerInset, Math.max(pointerInset, position));
    const labelInset = Math.min(50, size.trackWidth ? size.labelWidth / 2 / size.trackWidth * 100 : current.length);
    const labelPosition = Math.min(100 - labelInset, Math.max(labelInset, pointerPosition));
    const delta = next != null && value != null ? next - value : 0;
    const roomAfterValue = size.trackWidth * (1 - labelPosition / 100) - size.labelWidth / 2;
    const showTrend = !off && !!capacity && Math.abs(delta) >= 0.05 * capacity && roomAfterValue >= 14 * rem;
    const trendUp = delta > 0;
    const flows = { left: [] as ReactNode[], right: [] as ReactNode[] };
    if (battery && !off) {
        let leftRoom = trackWidth * pointerPosition / 100 - 8 * rem;
        let rightRoom = trackWidth - leftRoom - 16 * rem;
        for (const [direction, flow, tone] of [
            ["left", battery.discharging, "orange"], ["right", battery.charging, "green"],
        ] as const) {
            if (flow == null || flow <= 0) continue;
            const ratio = battery.maxPower > 0 ? flow / battery.maxPower : 0;
            const count = ratio < 0.25 ? 1 : ratio < 0.6 ? 2 : 3;
            const width = count * 9 * rem;
            if (width > Math.max(leftRoom, rightRoom)) continue;
            const side = direction === "left" ? leftRoom >= width ? "left" : "right" :
                rightRoom >= width ? "right" : "left";
            if (side === "left") leftRoom -= width;
            else rightRoom -= width;
            flows[side].push(<PowerIndicator key={direction} direction={direction} tone={tone} count={count} paused={paused} />);
        }
    }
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
                            {usualPosition != null && <div className={styles.usualWindTick} style={{ left: `${usualPosition}%` }}
                                aria-hidden="true" />}
                            {value != null && <div className={styles.pointer} style={{ left: `${pointerPosition}%` }} />}
                            {(["left", "right"] as const).map(side => flows[side].length > 0 &&
                                <div key={side} className={styles.gaugeFlow} data-side={side} style={{ left: `${pointerPosition}%` }}>
                                    {flows[side]}
                                </div>)}
                            <div className={styles.gaugeValue} style={{ left: `${labelPosition}%` }}>
                                <strong ref={size.label}>{current}</strong>
                                {showTrend && <span className={styles.gaugeTrend}>
                                    <PowerIndicator direction={trendUp ? "up" : "down"} tone={trendUp ? "green" : "orange"} />
                                </span>}
                            </div>
                        </div>
                    </div>
                </Tooltip>
                <div ref={size.limits} className={styles.gaugeLimits} data-usual={!!usualLabel && hasNotes}>
                    <span>0</span>
                    <span>{maximum}</span>
                    {usualLabel && <span ref={size.usual} className={styles.usualWindLabel}
                        style={{ left: `${size.usualLeft ?? usualLabelPosition}%` }}>{usualLabel.text}</span>}
                    {hasNotes && notes && <GaugeNotes parts={notes} noteRef={size.note} inline={size.inlineNote} left={size.noteLeft} />}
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

function tradeTooltip(price: Reading, text: ReturnType<typeof useForecastText>) {
    return <ForecastTooltip rows={[[text("Price"), price == null ? null : text("TradePrice").replace("{MONEY}", moneyAmount(price))]]}
        sentence={text("TradePriceHelp")} />;
}

function TradeAmount({ label, flow, price, importing = false }: {
    label: string; flow: number; price: Reading; importing?: boolean;
}) {
    const text = useForecastText();
    const amount = flow > 0 && flow < 0.01 ? "<0.01 MW" : powerAmount(flow);
    return <span className={styles.inlineRow}>
        <span className={styles.readingAmount}>{text("MeterValue").replace("{LABEL}", label).replace("{POWER}", amount)}</span>
        {flow > 0 && <>
            <span className={styles.tradeSeparator}>·</span>
            <Tooltip tooltip={tradeTooltip(price, text)}>
                <span className={styles.readingAmount}><MoneyAmount value={price == null ? null : flow * price * (importing ? -1 : 1)} signed /></span>
            </Tooltip>
        </>}
    </span>;
}

function WastedPower({ wasted, cause }: { wasted: number; cause?: WasteCause }) {
    const text = useForecastText();
    const key = cause === "bottleneck" ? "WasteBottleneck" : cause === "export" ? "WasteExport" :
        cause === "unconnected" ? "WasteUnconnected" : "Wasted";
    const hint = key === "Wasted" ? undefined : text(key + "Help");
    const row = <div className={styles.wastedPower}><span>{text(key).replace("{POWER}", powerAmount(wasted))}</span></div>;
    return hint ? <Tooltip tooltip={<ForecastTooltip sentence={hint} />}>{row}</Tooltip> : row;
}

function CityPower({ city, trade, nextProduction, importPrice, exportPrice, paused, power }: {
    city?: CityPowerReading; trade?: CityTradeReading; nextProduction: Reading;
    importPrice: Reading; exportPrice: Reading; paused: boolean; power: PowerForecast;
}) {
    const text = useForecastText();
    const production = city?.production ?? null;
    const consumption = city?.consumption ?? null;
    const availability = production == null || consumption == null ? null :
        consumption > 0 ? 50 * production / consumption : production > 0 ? 100 : 50;
    const delta = nextProduction != null && production != null ? nextProduction - production : 0;
    const trend = Math.abs(delta) >= Math.max(0.05, 0.05 * (production ?? 0));
    const net = trade ? trade.export - trade.import : 0;
    const limit = trade?.tradeScale ?? 10;
    const difference = production != null && consumption != null ? production - consumption : 0;
    const missing = city?.missing ?? Math.max(0, -difference);
    const availabilityRows: TooltipRow[] = [powerRow(text("Production"), production), powerRow(text("Consumption"), consumption),
        missing > 0 ? powerRow(text("Missing"), missing) : powerRow(text("Surplus"), Math.max(0, difference))];
    return (
        <>
            <CityMeter label={text("ElectricityAvailability")} position={availability}
                tooltip={availabilityRows.some(([, value]) => value) ? <ForecastTooltip rows={availabilityRows} sentence={paused ? text("CityPowerPaused") : undefined} /> : undefined}>
                <span>{text("MeterValue").replace("{LABEL}", text("Consumption")).replace("{POWER}", powerAmount(consumption))}</span>
                <span className={styles.productionReading}><span>{text("MeterValue").replace("{LABEL}", text("Production")).replace("{POWER}", powerAmount(production))}</span>
                    {trend && <Tooltip tooltip={<ForecastTooltip sentence={text("NextHourTip").replace("{POWER}", powerAmount(nextProduction))} />}>
                        <PowerIndicator direction={delta > 0 ? "up" : "down"} tone={delta > 0 ? "green" : "orange"} />
                    </Tooltip>}
                </span>
            </CityMeter>
            <CityMeter label={text("ElectricityTrade")} position={trade?.connected ? 50 + 50 * net / limit : null}
                trade net={net} limit={limit} paused={paused}
                tooltip={net !== 0 ? tradeTooltip(net < 0 ? importPrice : exportPrice, text) : undefined}>
                {trade?.connected ? <>
                    <TradeAmount label={text("Import")} flow={trade.import} price={importPrice} importing />
                    <TradeAmount label={text("Export")} flow={trade.export} price={exportPrice} />
                </> : <span>{text(trade ? "NoOutsideConnection" : "TradeUnavailable")}</span>}
            </CityMeter>
            {power.wasted != null && <WastedPower wasted={power.wasted} cause={power.wasteCause} />}
        </>
    );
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

function flowRate(value: Reading, charging: boolean): string | null {
    if (value == null || value <= 0) return null;
    return (charging ? "+" : "-") + (value < 0.01 ? "<0.01 MW" : powerAmount(value));
}

function BatteryStatus({ battery, charging, discharging }: {
    battery: BatteryReading; charging: string | null; discharging: string | null;
}) {
    const text = useForecastText();
    if (battery.capacity <= 0) return <div className={styles.batteryStatus} data-power-tone="grey">{text("SwitchedOff")}</div>;
    const mayDeplete = battery.mayDeplete;
    const outlook = mayDeplete == null ? "Forecast in a few minutes" :
        mayDeplete ? "May run out in the next 24 h" : "Will not run out in the next 24 h";
    const tone = mayDeplete == null ? "grey" : mayDeplete ? "red" : "green";
    return <div className={styles.batteryStatus}>
        {charging && <div className={styles.batteryRate} data-power-tone="green">
            <PowerIndicator direction="up" tone="green" />
            <span>{text("Charging").replace("{POWER}", charging)}</span>
        </div>}
        {discharging && <div className={styles.batteryRate} data-power-tone="orange">
            <PowerIndicator direction="down" tone="orange" />
            <span>{text("Discharging").replace("{POWER}", discharging)}</span>
        </div>}
        {!charging && !discharging && battery.charging != null && battery.discharging != null &&
            <div data-power-tone="grey">{battery.charge >= battery.capacity ? "Full" : text("Idle")}</div>}
        <div className={styles.batteryOutlook} data-tone={tone}>
            {mayDeplete != null && <Icon name={mayDeplete ? "storm" : "check"} />}
            <span>{outlook}</span>
        </div>
        {battery.switchedOff > 0 && <div data-power-tone="grey">
            {`${battery.switchedOff} of ${battery.count} switched off`}
        </div>}
    </div>;
}

function CurrentPower({ now, power, trade, steps, importPrice, exportPrice }: {
    now: CurrentConditions; power: PowerForecast; steps: ForecastStep[];
    trade?: CityTradeReading; importPrice: Reading; exportPrice: Reading;
}) {
    const paused = useValue(time.simulationPaused$);
    const text = useForecastText();
    const { full: clock } = useClock();
    const battery = power.batteryNow;
    const charging = flowRate(battery?.charging ?? null, true);
    const discharging = flowRate(battery?.discharging ?? null, false);
    const windReasons = now.windReasons ?? [];
    const solarReasons = now.solarReasons ?? [];
    const stormLoss = windReasons.find(stage => stage.name === "Storm")?.percent ?? 0;
    const storm = now.stoppedTurbines > 0 ? `Too strong: ${now.stoppedTurbines} of ${now.totalTurbines} stopped` :
        nonzero(stormLoss) ? `Storm limit ${signedPercent(stormLoss)}` : undefined;
    const stormStop = now.wind === 0 && now.stoppedTurbines > 0;
    const allStormStopped = now.stoppedTurbines > 0 && now.stoppedTurbines === now.totalTurbines;
    const windNotes = windReasons.filter(stage => stage.name !== "Storm" &&
        (!allStormStopped || (stage.name !== "Wind speed" && stage.name !== "Wind shadow")));
    const nextWind = nextHour(steps, now.exactMinute, "wind");
    const usualWind = now.windScale?.usualOutput;
    const nextSolar = nextHour(steps, now.exactMinute, "solar");
    const minimum = battery?.minimumPercent;
    return (
        <div className={styles.current}>
            <CityPower city={power.city} trade={trade} paused={paused} importPrice={importPrice} exportPrice={exportPrice} power={power}
                nextProduction={nextHour(steps, now.exactMinute, "production")} />
            <Gauge kind="wind" label={text("WindPower")} value={now.wind} capacity={now.maxWind}
                installed={!!now.ratedWind} next={nextWind} off={now.windOff} stormStop={stormStop}
                usual={now.totalTurbines > 0 && usualWind != null && Number.isFinite(usualWind)
                    ? { output: usualWind, text: text("UsualWindOutput").replace("{POWER}", powerAmount(usualWind)) }
                    : now.totalTurbines > 0 && now.windScale?.pending ? { text: text("UsualWindCalculating") } : undefined}
                notes={[<WindReading now={now} />, ...reasonParts(windNotes, now.wind, now.maxWind, text, storm ? 2 : 3)]}
                detail={storm && <div className={`${styles.stormNote} ${styles.cause}`} data-storm-stop={stormStop}>
                    <Icon name="storm" /><span>{storm}</span>
                </div>}
                tooltip={outputTooltip(windReasons, now.wind, now.maxWind, nextWind, text, clock)} />
            <Gauge kind="solar" label={text("SolarPower")} value={now.solar} capacity={now.maxSolar}
                installed={!!now.ratedSolar} next={nextSolar} off={now.solarOff}
                notes={reasonParts(solarReasons, now.solar, now.maxSolar, text)}
                tooltip={outputTooltip(solarReasons, now.solar, now.maxSolar, nextSolar, text, clock, now)} />
            {battery && <Gauge kind="battery" label={text("BatteryCharge")} value={battery.charge}
                capacity={battery.capacity} unit="MWh" battery={battery} paused={paused} off={battery.capacity <= 0}
                detail={<BatteryStatus battery={battery} charging={charging} discharging={discharging} />}
                tooltip={<ForecastTooltip title={`${powerAmount(battery.charge, "MWh")} / ${powerAmount(battery.capacity, "MWh")}`}
                    rows={[
                        [text("Now"), [charging, discharging].filter(Boolean).join(" · ") || null],
                        ["Lowest", minimum == null ? null : minimum > 0 && minimum < 1 ? "<1%" : `${number(minimum)}%`],
                    ]} sentence={text("GridBatteryTip")} />} />}
        </div>
    );
}

// At most one sentence about the weather, next to the warnings about power and batteries.
function alertRows(weather: WeatherNotice | undefined, smart: SmartAlert[], enabled: boolean, missing: number, text: ForecastText): AlertRow[] {
    const warnings = enabled ? [...smart] : [];
    if (missing > 0 && !warnings.some(row => row.currentShortage)) {
        warnings.push({ priority: -2, tone: "red", currentShortage: true,
            text: text("NotEnough").replace("{POWER}", missing < 0.01 ? "<0.01 MW" : powerAmount(missing)) });
    }
    const cloudy = warnings.findIndex(row => row.priority === 4);
    const battery = warnings.findIndex(row => row.priority === 1 || row.priority === -1);
    if (cloudy >= 0 && battery >= 0) {
        warnings[battery] = { ...warnings[battery], text: text("BatteryWithCloudOutlook")
            .replace("{BATTERY}", warnings[battery].text).replace("{CLOUDS}", warnings[cloudy].text) };
        warnings.splice(cloudy, 1);
    }
    warnings.sort((a, b) => Number(!!b.currentShortage) - Number(!!a.currentShortage) || a.priority - b.priority);
    const rows: AlertRow[] = warnings.slice(0, 2);
    if (weather) rows.splice(rows[0]?.currentShortage ? 1 : 0, 0, { ...weather, weather });
    return rows;
}

type ForecastClockText = { weather: string; shortage: string; battery: string };

function panelAlertRows(forecast: Partial<Forecast>, power: Partial<PowerForecast>, clockText: Partial<ForecastClockText>,
    twelveHours: boolean, smartWarnings: boolean, smartBadge: boolean, text: ForecastText) {
    const weather = twelveHours && clockText.weather && forecast.weatherNotice
        ? { ...forecast.weatherNotice, text: clockText.weather } : forecast.weatherNotice;
    const smart = smartBadge ? power.smartAlerts ?? [] : [];
    return alertRows(weather, twelveHours ? smart.map(alert => {
        const message = alert.priority === 0 ? clockText.shortage :
            alert.priority === 1 || alert.priority === -1 ? clockText.battery : undefined;
        return message ? { ...alert, text: message } : alert;
    }) : smart, smartWarnings, power.city?.missing ?? 0, text);
}

function panelAlertText(forecast: Partial<Forecast>, rows: AlertRow[], text: ForecastText) {
    if (!forecast.now) return text("Calculating");
    return [...rows.map(row => row.text),
        forecast.empty ? text(forecast.capacityPending ? "Calculating" : "NoPlants") : ""].filter(Boolean).join("\n");
}

function ClosedScreenPanel() {
    const text = useForecastText();
    const json = useClosedScreenPanel();
    const sample = useMemo(() => parseForecast<{ id: number; forecast: Forecast; power: PowerForecast;
        clockText: ForecastClockText; twelveHours: boolean; smartWarnings: boolean; smartBadge: boolean }>(json), [json]);
    const forecast = sample.forecast ?? {};
    const alerts = sample.id == null ? "" : panelAlertText(forecast, panelAlertRows(forecast, sample.power ?? {},
        sample.clockText ?? {}, !!sample.twelveHours, !!sample.smartWarnings, !!sample.smartBadge, text), text);
    useScreenText(sample.id != null, "closedPanel", alerts, undefined, sample.id);
    return null;
}

function alertDetails(weather: WeatherNotice | undefined, text: ForecastText, clock: Clock): ReactNode {
    if (!weather) return null;
    if (weather.peakStopped) return <ForecastTooltip
        title={text("StormStopTooltip").replace("{STOPPED}", String(weather.peakStopped)).replace("{TOTAL}", String(weather.totalTurbines))}
        rows={(weather.models ?? []).map(model => [model.name, `×${model.count}`])} />;
    if (weather.arrivalFrom == null || weather.arrivalTo == null) return null;
    return <ForecastTooltip rows={[[text("MayStart"), stripRange(weather.arrivalFrom, weather.arrivalTo, text, clock)]]} />;
}

function AlertList({ rows }: { rows: AlertRow[] }) {
    const text = useForecastText();
    const { full: clock } = useClock();
    if (rows.length === 0) return null;
    return (
        <section className={styles.alerts} aria-label={text("Alerts")}>
            {rows.map((row, index) => {
                const { weather, priority, tone } = row;
                const color = tone === "amber" ? styles.amber :
                    tone === "red" || priority < 2 ? styles.danger : priority < 4 ? styles.amber : priority === 4 ? styles.cloudy : styles.front;
                const icon = priority < 3 ? "storm" : priority === 3 ? "wind" : "front";
                const details = alertDetails(weather, text, clock);
                const strip = <div className={`${styles.alert} ${color}`}><Icon name={icon} /><span>{row.text}</span></div>;
                return details ? <Tooltip key={index} tooltip={details}>{strip}</Tooltip> : <div key={index}>{strip}</div>;
            })}
        </section>
    );
}

interface WeatherPeriod extends Period {
    label: "Calm" | "Storm" | "Strong wind" | "Weak wind";
}

interface PlotPeriod extends WeatherPeriod {
    index: number;
    lane: number;
    center: number;
}

function chartPeriods(windows: WeatherPeriod[], minute: number): PlotPeriod[] {
    // Leave room between neighboring labels while keeping each centered over its band.
    const laneWidth = (band: WeatherPeriod) => Math.max(24, band.to - band.from);
    const lanes: PlotPeriod[][] = [];
    const labelPriority = { Storm: 0, Calm: 1, "Strong wind": 2, "Weak wind": 3 };
    return windows.map((window, index) => ({
        ...window,
        index,
        from: Math.max(0, 100 * (window.from - minute) / minutesPerDay),
        to: Math.min(100, 100 * (window.to - minute) / minutesPerDay),
    })).filter(window => window.to > window.from).map(window => ({
        ...window,
        center: (window.from + window.to) / 2,
    })).sort((a, b) => labelPriority[a.label] - labelPriority[b.label] || a.center - b.center).map(window => {
        let lane = lanes.findIndex(row => row.every(previous =>
            Math.abs(window.center - previous.center) >= (laneWidth(window) + laneWidth(previous)) / 2));
        if (lane < 0) lane = lanes.length;
        const period = { ...window, lane };
        (lanes[lane] ??= []).push(period);
        return period;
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
    "Wind shadow": "WindShadow",
    "Storm stop": "Storm",
    "Storm limit": "Storm",
    "Low sun": "LowSun",
    "Snow on panels": "SnowOnPanels",
};

function stageKey(cause: string): string {
    return outputStageKeys[cause as OutputCause] ?? "Weather";
}

const weatherLabelKeys: Record<WeatherPeriod["label"], string> = {
    Calm: "Calm", Storm: "Storm", "Strong wind": "StrongWind", "Weak wind": "WeakWind",
};
const shortWeatherLabelKeys = { "Strong wind": "StrongWindShort", "Weak wind": "WeakWindShort" };

export function weatherLabelFit(available: number, full: number, short: number): "full" | "short" | "none" {
    return full <= available ? "full" : short <= available ? "short" : "none";
}

function Chart({ steps, now, uncertain, power, weather, offset, screenDiary }: {
    steps: ForecastStep[]; now: CurrentConditions; uncertain: boolean; power: PowerForecast;
    weather: WeatherPeriod[]; offset: number; screenDiary: boolean;
}) {
    const text = useForecastText();
    const { twelveHours, full: fullClock, axis: axisClock } = useClock();
    const clock = useRef({ minute: now.minute, days: 0 });
    if (now.minute < clock.current.minute - minutesPerDay / 2) clock.current.days++;
    clock.current.minute = now.minute;
    const position = (minute: number) => 100 * (minute - now.exactMinute) / minutesPerDay;
    const visible = steps.filter(step => position(step.minute) > 0 && position(step.minute - 60) < 100);
    const switchedOff = (now.windOff || now.solarOff) &&
        (!now.ratedWind || now.windOff) && (!now.ratedSolar || now.solarOff);
    const currentDemand = power.city?.consumption;
    const usesCurrentDemand = visible.some(step => step.demandCurrent);
    const hasDemand = currentDemand != null && steps.some(step => step.demand != null);
    const scale = axisMaximum(visible.reduce((peak, step) =>
        Math.max(peak, (step.wind ?? 0) + (step.solar ?? 0), step.demand ?? 0), hasDemand ? currentDemand : 0));
    const demandY = (value: number) => Math.min(99, Math.max(1, 100 - 100 * value / scale));
    const demandLine = hasDemand ? [`0,${demandY(currentDemand)}`, ...steps.flatMap(step =>
        step.demand == null ? [] : [`${10 * position(step.minute)},${demandY(step.demand)}`])].join(" ") : "";
    const demandTip = text(usesCurrentDemand ? "CityUseCurrentTip" : "CityUseForecastTip");
    const battery = power.battery ?? [];
    const hasBattery = battery.length > 1 && position(battery[0].minute + offset) < 100 &&
        position(battery[battery.length - 1].minute + offset) > 0;
    // The line keeps half its width from the edges, so a full or empty battery stays visible.
    const line = battery.map(point => `${10 * position(point.minute + offset)},${Math.min(98.8, Math.max(1.2, 100 - point.percent))}`).join(" ");
    const periods = chartPeriods(weather, now.exactMinute);
    const lanes = Math.max(0, ...periods.map(period => period.lane + 1));
    const labels = periods.map(period => ({
        full: text(weatherLabelKeys[period.label]),
        short: period.label === "Strong wind" || period.label === "Weak wind" ? text(shortWeatherLabelKeys[period.label]) : undefined,
    }));
    const labelLayout = periods.map((period, index) => [period.to - period.from, labels[index].full, labels[index].short].join("|")).join("\n");
    const labelArea = useRef<HTMLDivElement>(null);
    useLayoutEffect(() => {
        const area = labelArea.current;
        if (!area) return;
        const labels = area.querySelectorAll<HTMLDivElement>(`.${styles.periodLabel}`);
        const fit = () => {
            for (const label of labels) {
                const full = label.querySelector<HTMLSpanElement>("[data-label-full]");
                const short = label.querySelector<HTMLSpanElement>("[data-label-short]");
                if (!full) continue;
                full.style.display = "";
                if (short) short.style.display = "";
                const variant = weatherLabelFit(label.getBoundingClientRect().width, full.getBoundingClientRect().width,
                    short?.getBoundingClientRect().width ?? Infinity);
                full.style.display = variant === "full" ? "" : "none";
                if (short) short.style.display = variant === "short" ? "" : "none";
                label.style.visibility = variant === "none" ? "hidden" : "";
            }
        };
        fit();
        const observer = typeof ResizeObserver === "undefined" ? undefined : new ResizeObserver(fit);
        observer?.observe(area);
        window.addEventListener("resize", fit);
        return () => {
            observer?.disconnect();
            window.removeEventListener("resize", fit);
        };
    }, [labelLayout, lanes]);
    const ticks = visible.filter(step => step.minute % 360 === 0 && position(step.minute) > 13 && position(step.minute) < 87);
    const clockAxis = useRef<HTMLDivElement>(null);
    const axisLayout = ticks.map(step => step.minute).join(",");
    useLayoutEffect(() => {
        const axis = clockAxis.current;
        if (!axis || !twelveHours) return;
        const labels = Array.from(axis.querySelectorAll("span"));
        const start = labels[0];
        const end = labels[labels.length - 1];
        const ticks = labels.slice(1, -1);
        const fit = () => {
            let right = start.getBoundingClientRect().right;
            const endLeft = end.getBoundingClientRect().left;
            end.style.visibility = endLeft < right + 4 ? "hidden" : "";
            for (const tick of ticks) {
                const bounds = tick.getBoundingClientRect();
                const fits = bounds.left >= right + 4 && bounds.right + 4 <= endLeft;
                tick.style.visibility = fits ? "" : "hidden";
                if (fits) right = bounds.right;
            }
        };
        fit();
        const observer = typeof ResizeObserver === "undefined" ? undefined : new ResizeObserver(fit);
        observer?.observe(axis);
        window.addEventListener("resize", fit);
        return () => {
            observer?.disconnect();
            window.removeEventListener("resize", fit);
            end.style.visibility = "";
            for (const tick of ticks) tick.style.visibility = "";
        };
    }, [twelveHours, now.minute, now.exactMinute, axisLayout]);
    const plotHeight = 112;
    const axisNumber = (value: number) => number(value, value % 1 ? 2 : 0).replace(/(\.\d)0$/, "$1");
    return (
        <section className={styles.chart} aria-label={text("ChartLabel")}>
            <div className={styles.chartHeader}>
                <h2 className={styles.heading}>{text("Next24Hours")}</h2>
                <div className={styles.legend}>
                    {!!now.ratedWind && <span className={styles.legendItem}><i className={styles.windColumn} /><span>{text("Wind")}</span></span>}
                    {!!now.ratedSolar && <span className={styles.legendItem}><i className={styles.solarColumn} /><span>{text("Solar")}</span></span>}
                    {hasBattery && <span className={styles.legendItem}><i className={styles.batteryKey} /><span>{text("Battery")}</span></span>}
                    {hasDemand && <Tooltip tooltip={<ForecastTooltip sentence={demandTip} />}>
                        <span className={styles.legendItem}>
                            <svg className={styles.demandKey} viewBox="0 0 13 2" aria-hidden="true">
                                <path d="M0 1h3m2 0h3m2 0h3" stroke={demandColor} />
                            </svg>
                            <span>{text("CityUse")}</span>
                        </span>
                    </Tooltip>}
                </div>
            </div>
            <div className={styles.plotUnits}>MW</div>
            <div className={styles.chartBody}>
                <div ref={labelArea} className={styles.periodLabels} style={{ height: `${lanes * 1.8}em` }}>
                    {periods.map((period, index) => {
                        const bottom = `${period.lane * 1.8}em`;
                        const { full, short } = labels[index];
                        return <div key={index} className={styles.periodLabel} data-weather={period.label}
                            data-screen-band={screenDiaryBuild ? period.index : undefined}
                            style={{ left: `${period.center}%`, width: `${period.to - period.from}%`, bottom, whiteSpace: "nowrap" }}>
                            <Tooltip tooltip={<ForecastTooltip sentence={period.label === "Calm" ? text("CalmTip") : full} />}>
                                <span><span data-label-full="true">{full}</span>
                                    {short && <span data-label-short="true" style={{ display: "none" }}>{short}</span>}</span>
                            </Tooltip>
                        </div>;
                    })}
                </div>
                <div className={styles.plot} style={{ height: `${plotHeight}rem` }}>
                    {periods.map((period, index) => (
                        <div key={index} className={styles.shade} data-weather={period.label}
                            style={{ left: `${period.from}%`, width: `${period.to - period.from}%` }} />
                    ))}
                    <div className={styles.gridMiddle} />
                    {ticks.map(step => <div key={step.minute} className={styles.gridHour}
                        style={{ left: `${position(step.minute)}%` }} />)}
                    {visible.map(step => {
                        const percent = batteryPercentAt(battery, step.minute - offset);
                        const title = forecastTime(step.minute, text, fullClock);
                        const demand = powerAmount(step.demand ?? null);
                        const conditions = Array.from(new Set(weather.filter(period =>
                            period.from < step.minute && period.to > Math.max(now.exactMinute, step.minute - 60))
                            .map(period => text(weatherLabelKeys[period.label])))).join(", ");
                        const rows: TooltipRow[] = [
                            powerRow(text("Wind"), step.wind), powerRow(text("Solar"), step.solar),
                            [text("Battery"), percent == null ? null : percent > 0 && percent < 1 ? "<1%" : `${number(percent)}%`],
                            [text("CityUse"), step.demand == null ? null : step.demandCurrent ?
                                text("CityUseCurrent").replace("{POWER}", demand) : demand],
                            [text("Weather"), conditions || null],
                            [text("Cause"), step.cause ? text(chartCauses[step.cause] ?? stageKey(step.cause)) : null],
                        ];
                        const description = [title, ...rows.flatMap(([label, amount]) => amount ? [`${label} ${amount}`] : [])].join(" · ");
                        const lead = Math.max(0, position(step.minute) / 100);
                        return (
                            <div className={styles.column} key={clock.current.days * minutesPerDay + step.minute}
                                style={{ left: `${position(step.minute - 60)}%`, width: `${100 / 24}%` }}>
                                <Tooltip tooltip={<ForecastTooltip title={title} rows={rows}
                                    screenTip={screenDiary ? description : undefined} />} direction="up">
                                    <div className={styles.columnContent} aria-label={description} style={{ opacity: uncertain ? 1 - 0.18 * lead : 1 }}>
                                        {!switchedOff && <>
                                            <div className={styles.solarColumn} style={{ height: `${100 * (step.solar ?? 0) / scale}%` }} />
                                            <div className={styles.windColumn} style={{ height: `${100 * (step.wind ?? 0) / scale}%` }} />
                                            {(step.wind == null || step.solar == null) && <span className={styles.missingPower}>{unknown}</span>}
                                        </>}
                                    </div>
                                </Tooltip>
                            </div>
                        );
                    })}
                    {hasDemand && (
                        <svg className={styles.batteryLine} viewBox="0 0 1000 100" preserveAspectRatio="none" aria-hidden="true">
                            <polyline points={demandLine} fill="none" stroke={demandColor} strokeWidth="1" strokeDasharray="9 6" />
                        </svg>
                    )}
                    {hasBattery && (
                        <svg className={styles.batteryLine} viewBox="0 0 1000 100" preserveAspectRatio="none" aria-hidden="true">
                            <polyline points={line} fill="none" stroke={batteryColor} strokeWidth="1.6" strokeLinejoin="round" />
                        </svg>
                    )}
                    {switchedOff && <div className={styles.chartMessage}>{text("PlantsOff")}</div>}
                </div>
                {[100, 50, 0].map(percent => (
                    <div key={percent} className={styles.axisRow} style={{ bottom: `calc(1.7em + ${plotHeight * percent / 100}rem)` }}>
                        <span>{axisNumber(scale * percent / 100)}</span>
                        {hasBattery && <span className={styles.batteryPercent}>{percent}%</span>}
                    </div>
                ))}
                <div className={styles.clockAxis} ref={clockAxis} data-twelve-hour={twelveHours || undefined}>
                    <span className={styles.clockStart}>{axisClock(now.minute)}</span>
                    {ticks.map(step => <span key={step.minute} style={{ left: `${position(step.minute)}%` }}>
                        {axisClock(step.minute)}
                    </span>)}
                    <span className={styles.clockEnd}>{axisClock(now.minute)}</span>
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
            {headings.length > 0 && <div className={`${styles.detailRow} ${styles.detailHeader}`} role="row">
                {headings.map((heading, i) => <div key={heading} role="columnheader" style={{ width: `${widths[i]}%` }}>{heading}</div>)}
            </div>}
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
    const text = useForecastText();
    const units = useUnits(unknown);
    if (models.length === 0) return null;
    const rows: DetailRow[] = [];
    for (const model of models) {
        rows.push({
            id: model.id,
            cells: [
                model.name,
                model.count,
                units.length(model.height),
                `${turbineMegawatts(model.now)} / ${turbineMegawatts(model.maxWind)}`,
                model.status === "Switched off" ? "-" :
                    model.low == null || model.high == null ? unknown : `${turbineMegawatts(model.low)}–${turbineMegawatts(model.high)}`,
                <span className={model.status === "Storm stopped" ? styles.calmLabel : undefined}>{text({
                    "Running": "Running", "Throttled": "Throttled", "Storm stopped": "StormStopped",
                    "Unavailable": "Unavailable", "Switched off": "SwitchedOff", "Disconnected": "Disconnected", "Mixed": "Mixed",
                }[model.status])}</span>,
            ],
        });
        if (model.solarCount) {
            rows.push({ id: `${model.id}-solar`, subrow: true, cells: [text("SolarPanels"), model.solarCount, null,
                `${turbineMegawatts(model.solarNow ?? null)} / ${turbineMegawatts(model.solarRated ?? null)}`, null, null] });
        }
    }
    return (
        <section className={styles.section}>
            <h2 className={styles.heading}>{text("TurbineList")}</h2>
            <DetailTable label={text("TurbineList")} headings={["Model", "Number", "Height", "NowMaxMW", "RangeMW", "Status"].map(text)}
                className={styles.turbineTable} widths={[28, 7, 10, 21, 18, 16]} rows={rows} />
        </section>
    );
}

function WindAtTurbineHeight({ prevailing, rows, built }: { prevailing: Forecast["prevailing"]; rows: TurbineHeight[]; built: boolean }) {
    const text = useForecastText();
    const units = useUnits(unknown);
    return (
        <section className={styles.section}>
            <h2 className={styles.heading}>{text(built ? "WindAtTurbines" : "WindByHeight")}</h2>
            {rows.length > 0 && <DetailTable label={text("WindByHeight")} headings={["Height", "Now", "Range", "OutputPercent"].map(text)}
                widths={[20, 25, 30, 25]} rows={rows.map(row => ({
                    id: row.id,
                    cells: [
                        <Tooltip tooltip={<ForecastTooltip title={row.name} />}><span>{units.length(row.height)}</span></Tooltip>,
                        units.speed(row.now),
                        units.speedRange(row.low, row.high),
                        row.ratedShare == null ? unknown : `${number(row.ratedShare)}%`,
                    ],
                }))} />}
            <div className={styles.prevailing}>
                <span>{text("PrevailingWind")}</span>
                <span><strong>{units.speed(prevailing?.speed)}</strong></span>
                <WindHeading value={prevailing?.heading ?? null} from={prevailing?.windFrom} />
            </div>
        </section>
    );
}

function PowerDetails({ now, kind }: { now: CurrentConditions; kind: "wind" | "solar" }) {
    const text = useForecastText();
    const units = useUnits();
    const wind = kind === "wind";
    const scale = now.windScale;
    const rows: TooltipRow[] = wind ? [
        [text("WindNow"), scale?.current == null ? null : units.speed(scale.current, 1)],
        [text("GoodWindFrom"), scale?.good == null ? null : units.speed(scale.good, 1)],
        [text("StormStopFrom"), scale?.stop == null ? null : units.speed(scale.stop, 1)],
    ] : [[text("ClearSky"), now.possibleSolar == null ? null : powerAmount(now.possibleSolar)]];
    if (!(wind ? now.ratedWind : now.ratedSolar) || !rows.some(([, value]) => value != null)) return null;
    const label = text(wind ? "WindPower" : "SolarPower");
    return (
        <section className={styles.section} aria-label={label}>
            <h2 className={styles.heading}>{label}</h2>
            <DetailTable label={label} headings={[]} widths={[65, 35]} rows={rows.flatMap(([name, value]) =>
                value == null ? [] : [{ id: name, cells: [name, value] }])} />
        </section>
    );
}

function WarningToggle({ smartWarnings }: { smartWarnings: boolean }) {
    const text = useForecastText();
    const warningTooltip = text(smartWarnings ? "WarningsOn" : "WarningsOff");
    return (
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
    );
}

function PriceNow({ prices }: { prices?: ForecastPrices }) {
    const text = useForecastText();
    const label = text("PriceNow");
    const rows: [string, Reading | undefined][] = [
        ["SellExport", prices?.exportPerMegawatt],
        ["BuyImport", prices?.importPerMegawatt],
        ["CityServiceFee", prices?.feePerMegawatt],
    ];
    return (
        <section className={styles.section}>
            <DetailTable label={label} headings={[label, text("PricePerMWh").replace("{CURRENCY}", currencySymbol)]}
                widths={[65, 35]} rows={rows.map(([key, price]) => ({
                    id: key, cells: [text(key), price == null ? unknown : number(price / 24)],
                }))} />
        </section>
    );
}

function Details({ forecast, fee, importPrice, imported, open }: {
    forecast: Partial<Forecast>; fee: Reading; importPrice: Reading; imported: number; open: boolean;
}) {
    const text = useForecastText();
    const { full: clock } = useClock();
    const { runMinute, nextRunMinute, now } = forecast;
    const nextDay = runMinute != null && nextRunMinute != null &&
        nextRunMinute < runMinute && (now?.minute ?? 0) >= runMinute;
    return (
        <>
            <Button className={styles.details} variant="flat" focusKey="dynamicWindSolar.details" onSelect={toggleDetails} aria-expanded={open}>
                <span>{text("Details")}</span><span className={open ? styles.expanded : undefined}><Icon name="chevron" /></span>
            </Button>
            {open && (
                <div className={styles.detailBody}>
                    <PriceNow prices={forecast.prices} />
                    {(!forecast.empty || imported > 0) && <>
                        <MoneyByModel money={forecast.money} fee={fee} imported={imported}
                            importPrice={importPrice} />
                        <Turbines models={forecast.models ?? []} />
                        <WindAtTurbineHeight prevailing={forecast.prevailing} rows={forecast.turbineHeights ?? []}
                            built={(forecast.models ?? []).some(model => model.count > 0)} />
                        {runMinute != null && nextRunMinute != null && (
                            <section className={styles.section}>
                                <h2 className={styles.heading}>{text("Timing")}</h2>
                                <div className={styles.secondary}>
                                    {text("Updates").replace("{LAST}", clock(runMinute)).replace("{NEXT}", stripTime(
                                        nextRunMinute + (nextDay ? minutesPerDay : 0), text, clock))}
                                    {forecast.uncertain ? ` · ${text("LessCertain")}` : ""}
                                </div>
                            </section>
                        )}
                        {now && <><PowerDetails now={now} kind="wind" /><PowerDetails now={now} kind="solar" /></>}
                    </>}
                </div>
            )}
        </>
    );
}

function AddOns({ entries, open }: { entries: AddOn[]; open: boolean }) {
    const text = useForecastText();
    return (
        <section>
            <Button className={styles.details} variant="flat" focusKey="dynamicWindSolar.addOns" sounds={null}
                onSelect={toggleAddOns} aria-expanded={open}>
                <span>{text("AddOns")}</span><span className={open ? styles.expanded : undefined}><Icon name="chevron" /></span>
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
                            <span className={styles.secondary}>{text("Installed")}</span> :
                            <Button className={styles.addOnButton} variant="flat" sounds={null}
                                onSelect={() => getAddOn(entry.id)}><span>{text("GetIt")}</span></Button>}
                    </div>
                );
            })}
        </section>
    );
}

export function ForecastControl() {
    const text = useForecastText();
    const { twelveHours, full: clock } = useClock();
    const title = text("ForecastTitle");
    const json = useValue(forecastBinding);
    const powerJson = useValue(powerForecastBinding);
    const clockTextJson = useValue(forecastClockTextBinding);
    const open = useValue(openBinding);
    const detailsOpen = useValue(detailsBinding);
    const addOnsJson = useValue(addOnsBinding);
    const addOnsOpen = useValue(addOnsOpenBinding);
    const addOns = useMemo(() => parseForecast<{ entries: AddOn[] }>(addOnsJson).entries, [addOnsJson]);
    const smartWarnings = useValue(smartWarningsBinding);
    const smartBadge = useValue(smartBadgeBinding) && smartWarnings;
    const [noticeTitle, noticeText] = useValue(noticeBinding).split("\n");
    const forecast = useMemo(() => parseForecast<Forecast>(json), [json]);
    const power = useMemo(() => parseForecast<PowerForecast>(powerJson), [powerJson]);
    const clockText = useMemo(() => parseForecast<ForecastClockText>(clockTextJson), [clockTextJson]);
    const fee = forecast.prices?.fee ?? null;
    const importPrice = forecast.prices?.importPerMegawatt ?? null;
    const exportPrice = forecast.prices?.exportPerMegawatt ?? null;
    const badge = smartBadge || forecast.badge;
    const now = forecast.now;
    const minute = now?.exactMinute ?? forecast.exactMinute ?? 0;
    const offset = power.sampleMinute == null ? 0 : minutesPerDay * Math.round((minute - power.sampleMinute) / minutesPerDay);
    const rows = panelAlertRows(forecast, power, clockText, twelveHours, smartWarnings, smartBadge, text);
    const screenDiary = screenDiaryBuild && open && json.startsWith('{"screenDiary":true,');
    const displayedAlerts = screenDiary ? panelAlertText(forecast, rows, text) : "";
    const diaryKey = useMemo(() => screenDiary ? screenPanelKey(json, powerJson, clockTextJson, addOnsJson) : "",
        [screenDiary, json, powerJson, clockTextJson, addOnsJson]);
    const diaryUnits = screenDiaryBuild && useUnits().speedUnit === "mph" ? 1 : 0;
    const control = useRef<HTMLDivElement>(null);
    const lowerEdge = useRef<HTMLDivElement>(null);
    const headerContent = useRef<HTMLDivElement>(null);
    const scroll = useRef<HTMLDivElement>(null);
    useScreenPanelText(screenDiary, scroll, diaryKey, displayedAlerts, detailsOpen, addOnsOpen, twelveHours, diaryUnits);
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
    const header = (
        <div className={styles.panelTitle} ref={headerContent}>
            <Icon name="wind" color={windColor} /><span className={styles.titleText}>{title}</span>
            <WarningToggle smartWarnings={smartWarnings} />
            {now && <span className={styles.now}>{text("NowTime").replace("{TIME}", clock(now.minute))}</span>}
        </div>
    );
    return (
        <div className={styles.control} ref={control}>
            {screenDiaryBuild && <ClosedScreenPanel />}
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
                            <div className={styles.section} role="status"><span>{text("Calculating")}</span></div>
                        ) : (
                            <>
                                <CurrentPower now={now} power={power} trade={forecast.trade}
                                    steps={forecast.chart ?? []} importPrice={importPrice} exportPrice={exportPrice} />
                                <AlertList rows={rows} />
                                {forecast.empty ? (
                                    <div className={styles.section}>
                                        <p role={forecast.capacityPending ? "status" : undefined}>
                                            {text(forecast.capacityPending ? "Calculating" : "NoPlants")}
                                        </p>
                                        <WindReading now={now} />
                                    </div>
                                ) : (
                                    <>
                                        <Chart steps={forecast.chart ?? []} now={now} uncertain={forecast.uncertain === true}
                                            power={power} weather={forecast.bands ?? []} offset={offset} screenDiary={screenDiary} />
                                        {forecast.money && <MoneyResult money={forecast.money} fee={fee} />}
                                    </>
                                )}
                                <Details forecast={forecast} fee={fee} importPrice={importPrice} imported={forecast.trade?.import ?? 0}
                                    open={detailsOpen} />
                            </>
                        )}
                        {Array.isArray(addOns) && addOns.length > 0 && <AddOns entries={addOns} open={addOnsOpen} />}
                    </Scrollable>
                </Panel>
            </>}
        </div>
    );
}
