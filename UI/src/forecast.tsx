import { useMemo, useRef } from "react";
import { bindTrigger, bindValue, useValue } from "cs2/api";
import { Button, Panel, Tooltip } from "cs2/ui";
import styles from "./forecast.module.css";

type Reading = number | null;
type AlertKind = "Front" | "Storm" | "LowWind" | "LowSolar";

interface CurrentConditions {
    minute: number;
    exactMinute: number;
    speed: Reading;
    heading: Reading;
    clouds: Reading;
    wind: Reading;
    solar: Reading;
    ratedWind: Reading;
    ratedSolar: Reading;
    daylightHours: Reading;
    sunrise: Reading;
    sunset: Reading;
    sunshineHours: Reading;
}

interface ForecastStep {
    minute: number;
    wind: Reading;
    solar: Reading;
    speed: Reading;
    heading: Reading;
    clouds: Reading;
    frontInInterval: boolean;
    stormInInterval: boolean;
    stoppedTurbines: number;
    totalTurbines: number;
}

interface ForecastAlert {
    kind: AlertKind;
    from: number;
    to: number;
    ongoing: boolean;
    beyondForecast: boolean;
    arrivalFrom: Reading;
    arrivalTo: Reading;
    arrivalRevision: number;
    peakStopped: number;
    totalTurbines: number;
    models: { name: string; count: number }[];
}

interface TurbineModel {
    id: number;
    name: string;
    count: number;
    height: Reading;
    now: Reading;
    rated: Reading;
    low: Reading;
    high: Reading;
    status: "Running" | "Throttled" | "Storm stopped" | "Unavailable" | "Mixed";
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
    exportValue: Reading;
    balance: Reading;
}

interface MoneyForecast extends MoneyValues {
    baseUpkeep: number;
    importValue: Reading;
    models: (MoneyValues & { id: number; name: string; count: number })[];
}

interface Forecast {
    badge?: boolean;
    empty?: boolean;
    fixedDaylight?: boolean;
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

const group = "dynamicWindSolar";
const forecastBinding = bindValue<string>(group, "forecast", "{}");
const openBinding = bindValue<boolean>(group, "panelOpen", false);
const togglePanel = bindTrigger(group, "togglePanel");
const noticeBinding = bindValue<string>(group, "notice", "");
const dismissNotice = bindTrigger(group, "dismissNotice");
const title = "Wind & solar forecast";
const unknown = "–";
const minutesPerDay = 1440;

const alertLabels: Record<AlertKind, string> = {
    Front: "Weather front",
    Storm: "Storm shutdown",
    LowWind: "Low wind power",
    LowSolar: "Low solar power",
};

const chartEvents = {
    front: { icon: "front", label: "Weather front" },
    partialStorm: { icon: "storm", label: "Some turbines stopped by storm" },
    storm: { icon: "storm", label: "All turbines stopped by storm" },
    intervalStorm: { icon: "storm", label: "Storm shutdown during this hour" },
} as const;

function eventOf(step?: ForecastStep): keyof typeof chartEvents | null {
    if (step && step.stoppedTurbines > 0)
        return step.stoppedTurbines === step.totalTurbines ? "storm" : "partialStorm";
    if (step?.stormInInterval) return "intervalStorm";
    return step?.frontInInterval ? "front" : null;
}

function number(value: Reading, digits = 0): string {
    return value == null ? unknown : value.toFixed(digits);
}

function moneyAmount(value: Reading, signed = false): string {
    if (value == null) return unknown;
    const sign = value < 0 ? "−" : value > 0 && signed ? "+" : "";
    return `${sign}¢${String(Math.round(Math.abs(value))).replace(/\B(?=(\d{3})+$)/g, ",")}`;
}

function Balance({ value }: { value: Reading }) {
    const color = value == null || value === 0 ? undefined : value > 0 ? styles.surplus : styles.deficit;
    return <span className={color}>{moneyAmount(value, true)}</span>;
}

function Money({ money }: { money: MoneyForecast }) {
    return (
        <div className={styles.section}>
            <div className={styles.heading}>Money <span className={styles.secondary}>per month at current output</span></div>
            <div className={styles.readings}>
                <div className={styles.reading}>
                    <span className={styles.secondary}>Upkeep</span>
                    <strong>{moneyAmount(money.upkeep)}</strong>
                    {Math.round(money.baseUpkeep) !== Math.round(money.upkeep) &&
                        <span className={styles.secondary}>base game {moneyAmount(money.baseUpkeep)}</span>}
                </div>
                <div className={styles.reading}>
                    <span className={styles.secondary}>Export value</span>
                    <strong>{moneyAmount(money.exportValue)}</strong>
                </div>
                <div className={styles.reading}>
                    <span className={styles.secondary}>Profit if all sold</span>
                    <strong><Balance value={money.balance} /></strong>
                </div>
            </div>
            <div className={styles.secondary}>Export value minus upkeep. The city may use some of this power itself.</div>
            <div className={styles.importValue}>
                <span>Import saved if used in the city</span>
                <strong>{moneyAmount(money.importValue)}</strong>
            </div>
            <div className={`${styles.tableRow} ${styles.tableHeader}`}>
                <span className={styles.model}>Model</span>
                <span className={styles.count}>#</span>
                <span className={styles.moneyColumn}>Upkeep</span>
                <span className={styles.moneyColumn}>Export value</span>
                <span className={styles.moneyColumn}>Profit if sold</span>
            </div>
            {money.models.map(model => (
                <div className={styles.tableRow} key={model.id}>
                    <span className={styles.model}>{model.name}</span>
                    <span className={styles.count}>{model.count}</span>
                    <span className={styles.moneyColumn}>{moneyAmount(model.upkeep)}</span>
                    <span className={styles.moneyColumn}>{moneyAmount(model.exportValue)}</span>
                    <span className={styles.moneyColumn}><Balance value={model.balance} /></span>
                </div>
            ))}
        </div>
    );
}

function windIcon() {
    return (
        <svg className={styles.windIcon} viewBox="0 0 24 24" fill="none" aria-hidden="true">
            <path d="M3 8h11a2.5 2.5 0 1 0-2.5-2.5M3 12h16a2.5 2.5 0 1 1-2.5 2.5M3 16h8a2.5 2.5 0 1 1-2.5 2.5"
                stroke="#ffffff" strokeWidth="1.75" strokeLinecap="round" />
        </svg>
    );
}

const iconShapes = {
    wind: <path d="M3 8h11a2.5 2.5 0 1 0-2.5-2.5M3 12h16a2.5 2.5 0 1 1-2.5 2.5M3 16h8a2.5 2.5 0 1 1-2.5 2.5" />,
    solar: <path d="M12 8a4 4 0 1 0 0 8a4 4 0 1 0 0-8M12 2v3M12 19v3M2 12h3M19 12h3M5 5l2 2M17 17l2 2M19 5l-2 2M7 17l-2 2" />,
    clock: <path d="M12 3a9 9 0 1 0 0 18a9 9 0 1 0 0-18M12 7v5l4 2" />,
    front: <path d="M7 13a4 4 0 0 1 .5-8a5 5 0 0 1 9.3 1.5a3.3 3.3 0 0 1 .7 6.5zM4 17h11M8 21h11" />,
    storm: <path d="M12 3l10 18H2zM12 10v5M12 18v.5" />
};

function Icon({ name, color }: { name: keyof typeof iconShapes; color: string }) {
    return (
        <svg className={styles.icon} viewBox="0 0 24 24" fill="none" stroke={color} strokeWidth="2.2"
            strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            {iconShapes[name]}
        </svg>
    );
}

const windColor = "#70d6f1";
const solarColor = "#ffc96a";
const frontColor = "#c4e7f2";
const stormColor = "#ff9a5c";
const mutedColor = "#c0d0da";
const alertIcons: Record<ForecastAlert["kind"], { name: keyof typeof iconShapes; color: string }> = {
    Front: { name: "front", color: frontColor },
    Storm: { name: "storm", color: stormColor },
    LowWind: { name: "wind", color: windColor },
    LowSolar: { name: "solar", color: solarColor }
};

// The smallest round number that fits the peak, so the axis reads 100, 250, 400 rather than 266.
function axisMaximum(peak: number): number {
    if (peak <= 1) return 1;
    const unit = Math.pow(10, Math.floor(Math.log10(peak)));
    return [1, 1.5, 2, 3, 4, 5, 6, 8, 10].map(step => step * unit).find(value => value >= peak) ?? 10 * unit;
}

function parseForecast(json: string): Forecast {
    try {
        return JSON.parse(json) ?? {};
    } catch {
        return {};
    }
}

function localClock(minute: number): string {
    const time = ((minute % minutesPerDay) + minutesPerDay) % minutesPerDay;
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

function periodEnd(from: number, to: number): string {
    return Math.floor(from / minutesPerDay) === Math.floor(to / minutesPerDay) ? localClock(to) : forecastTime(to);
}

function alertPeriod(alert: ForecastAlert): string {
    if (alert.arrivalFrom != null && alert.arrivalTo != null) {
        return `${forecastDay(alert.arrivalFrom)} around ${localClock(alert.arrivalFrom)}-${periodEnd(alert.arrivalFrom, alert.arrivalTo)}`;
    }

    const from = alert.ongoing ? "Now" : forecastTime(alert.from);
    const to = alert.beyondForecast ? "Beyond forecast" : periodEnd(alert.from, alert.to);
    return `${from} – ${to}`;
}

function WindHeading({ value }: { value: Reading }) {
    const directions = ["north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest"];
    const heading = value == null ? null : ((value % 360) + 360) % 360;
    const direction = heading == null ? "Wind direction unknown" :
        `Wind heading ${directions[Math.round(heading / 45) % directions.length]}`;
    return (
        <Tooltip tooltip={direction}>
            <span className={styles.direction} aria-label={direction}
                style={heading == null ? undefined : { transform: `rotate(${heading}deg)` }}>
                {heading == null ? unknown : "↑"}
            </span>
        </Tooltip>
    );
}

function Daylight({ now, fixedDaylight }: { now: CurrentConditions; fixedDaylight: boolean }) {
    let daylight = unknown;
    if (now.sunrise != null && now.sunset != null)
        daylight = `${localClock(now.sunrise)} - ${localClock(now.sunset)} · ${number(now.daylightHours, 1)} h`;
    else if (now.daylightHours === 24)
        daylight = "Polar day";
    else if (now.daylightHours === 0)
        daylight = "Polar night";

    return (
        <div className={styles.daylight}>
            <Icon name="solar" color={solarColor} />
            <span>{fixedDaylight ? "Fixed daylight" : `Daylight ${daylight}`}</span>
            <span className={styles.secondary}>Typical sunshine {now.sunshineHours == null ? unknown :
                `${number(now.sunshineHours, 1)} h`}</span>
        </div>
    );
}

function Now({ now, fixedDaylight }: { now: CurrentConditions; fixedDaylight: boolean }) {
    return (
        <section className={styles.section} aria-label="Current conditions">
            <h2 className={styles.heading}>Now <span className={styles.secondary}>{localClock(now.minute)}</span></h2>
            <div className={styles.readings}>
                <div className={styles.reading}>
                    <span className={styles.secondary}>Wind speed</span>
                    <div className={styles.readingValue}>
                        {now.speed == null ? unknown : `${number(now.speed)} km/h`}
                        <WindHeading value={now.heading} />
                    </div>
                </div>
                <div className={styles.reading}>
                    <span className={styles.secondary}>Cloud cover</span>
                    <strong>{now.clouds == null ? unknown : `${number(now.clouds * 100)}%`}</strong>
                </div>
                <div className={styles.reading}>
                    <span className={styles.secondary}>Wind MW</span>
                    <strong className={styles.nowPower}>{`${number(now.wind, 1)} / ${number(now.ratedWind, 1)}`}</strong>
                </div>
                <div className={styles.reading}>
                    <span className={styles.secondary}>Solar MW</span>
                    <strong className={styles.nowPower}>{`${number(now.solar, 1)} / ${number(now.ratedSolar, 1)}`}</strong>
                </div>
            </div>
            <Daylight now={now} fixedDaylight={fixedDaylight} />
        </section>
    );
}

function WindAtTurbineHeight({ prevailing, rows }: { prevailing: Forecast["prevailing"]; rows: TurbineHeight[] }) {
    return (
        <section className={styles.section} aria-label="Wind at turbine height">
            <div className={styles.prevailing}>
                <span>Prevailing wind this month</span>
                <strong>{prevailing?.speed == null ? unknown : `${number(prevailing.speed)} km/h`}</strong>
                <WindHeading value={prevailing?.heading ?? null} />
            </div>
            <h2 className={styles.heading}>Wind at turbine height <span className={styles.secondary}>km/h</span></h2>
            <div role="table" aria-label="Wind speeds and share of rated power by turbine model">
                <div role="row" className={`${styles.windHeightRow} ${styles.tableHeader}`}>
                    <span role="columnheader" className={styles.model}>Model</span>
                    <span role="columnheader" className={styles.height}>m</span>
                    <span role="columnheader" className={styles.windNow}>Now</span>
                    <span role="columnheader" className={styles.windRange}>24 h low–high</span>
                    <span role="columnheader" className={styles.windShare}>Power %</span>
                </div>
                {rows.map(row => (
                    <div key={row.id} role="row" className={styles.windHeightRow}>
                        <span role="cell" className={styles.model}>{row.name}</span>
                        <span role="cell" className={styles.height}>{number(row.height)}</span>
                        <span role="cell" className={styles.windNow}>{number(row.now)}</span>
                        <span role="cell" className={styles.windRange}>
                            {row.low == null || row.high == null ? unknown : `${number(row.low)}–${number(row.high)}`}
                        </span>
                        <span role="cell" className={styles.windShare}>
                            {row.ratedShare == null ? unknown : `${number(row.ratedShare)}%`}
                        </span>
                    </div>
                ))}
            </div>
            <div className={`${styles.windNote} ${styles.secondary}`}>Built models: average of your sites. Others: map average.</div>
        </section>
    );
}

function AlertList({ alerts }: { alerts: ForecastAlert[] }) {
    return (
        <section className={styles.section} aria-label="Forecast alerts">
            <h2 className={styles.heading}>Alerts</h2>
            {alerts.length === 0 && <div className={styles.secondary}>No alerts in the next 24 hours.</div>}
            {alerts.map((alert, index) => (
                <div className={styles.alert} key={`${alert.kind}-${index}`}>
                    <div className={styles.alertHeading}>
                        <div className={styles.alertTitle}>
                            <Icon {...alertIcons[alert.kind]} />
                            <strong>{alertLabels[alert.kind]}</strong>
                        </div>
                        <span className={styles.secondary}>
                            {alertPeriod(alert)}
                        </span>
                    </div>
                    {!!alert.arrivalRevision && (
                        <div className={styles.alertDetails}>
                            {alert.arrivalRevision < 0 ? "Earlier" : "Later"} than previously expected.
                        </div>
                    )}
                    {alert.kind === "Storm" && (
                        <div className={styles.alertDetails}>
                            {`Up to ${alert.peakStopped} of ${alert.totalTurbines} ${alert.totalTurbines === 1 ? "turbine" : "turbines"} may stop generating wind power at the same time.`}
                            {alert.models.length > 0 && (
                                <div>{`Maximum affected by model · ${alert.models.map(({ name, count }) => `${name} ×${count}`).join(", ")}`}</div>
                            )}
                        </div>
                    )}
                </div>
            ))}
        </section>
    );
}

// The next 24 hours, starting at the current time. Columns are placed by their clock time and glide to the left.
function Chart({ steps, now, uncertain }: { steps: ForecastStep[]; now: CurrentConditions; uncertain: boolean }) {
    // Clock minutes restart at midnight, so count the days to keep each column's identity.
    const clock = useRef({ minute: now.exactMinute, days: 0 });
    if (now.exactMinute < clock.current.minute - minutesPerDay / 2) clock.current.days++;
    clock.current.minute = now.exactMinute;

    // The last column only slides into view during the current hour.
    const visible = steps.filter(step => step.minute - 60 < now.exactMinute + minutesPerDay);
    const peak = visible.reduce((highest, step) => Math.max(highest, (step.wind ?? 0) + (step.solar ?? 0)), 0);
    const scale = axisMaximum(peak);
    const columnMinutes = 60;
    const barHeight = 100;
    const position = (minute: number) => 100 * (minute - now.exactMinute) / minutesPerDay;
    const identity = (step: ForecastStep) => clock.current.days * minutesPerDay + step.minute;
    const keyEvents = (Object.keys(chartEvents) as (keyof typeof chartEvents)[])
        .filter(event => visible.some(step => eventOf(step) === event));
    // One icon per event, on its first column that is not cut off by the left edge.
    const showsIcon = (index: number) => {
        const event = eventOf(steps[index]);
        if (position(steps[index].minute - columnMinutes) > 96.5) return false;
        if (index === 0) return event !== eventOf(steps[1]) && position(steps[0].minute) > 3;
        return index === 1 || event !== eventOf(steps[index - 1]);
    };
    const labelled = steps.filter(step => step.minute % 180 === 0 && position(step.minute) > 13 && position(step.minute) < 95);
    return (
        <section className={styles.section} aria-label="24-hour power chart">
            <div className={styles.chartHeader}>
                <h2 className={styles.heading}>Next 24 hours</h2>
                <div className={styles.legend}>
                    <span className={`${styles.swatch} ${styles.wind}`} />Wind power
                    <span className={`${styles.swatch} ${styles.solar}`} />
                    <Tooltip tooltip="Solar power is an average. Passing clouds can cause short-term changes.">
                        <span>Solar power</span>
                    </Tooltip>
                </div>
            </div>
            <div className={styles.chart}>
                <div className={styles.axis}>
                    <div className={styles.axisTop}>{number(scale, scale < 10 && scale % 1 ? 1 : 0)} MW</div>
                    <div className={styles.axisMiddle}>{number(scale / 2, scale < 20 && (scale / 2) % 1 ? 1 : 0)}</div>
                    <div className={styles.axisBottom}>0</div>
                    <div className={styles.axisSpeed}><Icon name="wind" color={mutedColor} />km/h</div>
                    <div className={styles.axisTime}><Icon name="clock" color={mutedColor} /></div>
                </div>
                <div className={styles.timeline}>
                    <div className={styles.plot} />
                    {steps.map((step, index) => {
                        const event = eventOf(step);
                        const turbineCount = step.totalTurbines === 1 ? "1 turbine" : `${step.totalTurbines} turbines`;
                        const shutdown = event === "storm" ? `Storm shutdown: all ${turbineCount}` :
                            event === "partialStorm" ? `Storm shutdown: ${step.stoppedTurbines} of ${turbineCount}` :
                            event === "intervalStorm" ? chartEvents.intervalStorm.label : "";
                        const events = [step.frontInInterval ? "Weather front" : "", shutdown]
                            .filter(Boolean).join(", ");
                        const heading = step.heading == null ? unknown : `${Math.round((step.heading % 360 + 360) % 360) % 360}°`;
                        const clouds = step.clouds == null ? unknown : `${number(step.clouds * 100)}%`;
                        const readings = `${forecastTime(step.minute)} · Wind ${number(step.wind, 1)} MW · Solar ${number(step.solar, 1)} MW` +
                            ` · ${number(step.speed)} km/h · Heading ${heading} · Clouds ${clouds}`;
                        const description = events ? `${readings} · ${events}` : readings;
                        const lead = Math.max(0, Math.min(1, (step.minute - now.exactMinute - 180) / (minutesPerDay - 180)));
                        const opacity = uncertain ? 1 - 0.2 * lead * lead * (3 - 2 * lead) : 1;
                        return (
                            <div className={styles.column} key={identity(step)}
                                style={{ left: `${position(step.minute - columnMinutes)}%`, width: `${100 * columnMinutes / minutesPerDay}%` }}>
                                <Tooltip tooltip={description}>
                                    <div className={styles.columnContent} aria-label={description}>
                                        <div className={`${styles.event} ${event ? styles[event] : ""}`}>
                                            {event && showsIcon(index) && <Icon name={chartEvents[event].icon} color="#21323f" />}
                                        </div>
                                        <div className={styles.bars} style={{ height: `${barHeight}rem`, opacity }}>
                                            {(step.wind == null || step.solar == null) &&
                                                <span className={styles.missingPower} aria-hidden="true">-</span>}
                                            <div className={styles.solar} style={{ height: `${(step.solar ?? 0) * barHeight / scale}rem`, opacity: step.solar ? 1 : 0 }} />
                                            <div className={styles.wind} style={{ height: `${(step.wind ?? 0) * barHeight / scale}rem` }} />
                                        </div>
                                    </div>
                                </Tooltip>
                            </div>
                        );
                    })}
                    <div className={styles.gridTop} />
                    <div className={styles.gridMiddle} />
                    <div className={styles.nowLine} />
                    <div className={styles.nowLabel}>
                        <div className={styles.speed}>{number(now.speed)}</div>
                        <div className={styles.time}>Now</div>
                    </div>
                    {labelled.map(step => (
                        <div className={styles.label} key={identity(step)} style={{ left: `${position(step.minute)}%` }}>
                            <div className={styles.tick} />
                            <div className={styles.speed}>{number(step.speed)}</div>
                            <div className={styles.time}>{localClock(step.minute)}</div>
                        </div>
                    ))}
                </div>
            </div>
            {keyEvents.length > 0 && (
                <div className={styles.chartKey}>
                    {keyEvents.map(event => (
                        <div className={styles.keyEntry} key={event}>
                            <span className={`${styles.keyIcon} ${styles[event]}`}><Icon name={chartEvents[event].icon} color="#21323f" /></span>
                            {chartEvents[event].label}
                        </div>
                    ))}
                </div>
            )}
        </section>
    );
}

function Turbines({ models }: { models: TurbineModel[] }) {
    if (models.length === 0) return null;

    return (
        <section className={styles.section} aria-label="Wind turbines by model">
            <h2 className={styles.heading}>Wind turbines <span className={styles.secondary}>24-hour range</span></h2>
            <div role="table" aria-label="Turbine output in megawatts">
                <div role="row" className={`${styles.tableRow} ${styles.tableHeader}`}>
                    <span role="columnheader" className={styles.model}>Model</span>
                    <span role="columnheader" className={styles.count}>No.</span>
                    <span role="columnheader" className={styles.height}>m</span>
                    <span role="columnheader" className={styles.power}>Now / rated MW</span>
                    <span role="columnheader" className={styles.power}>Low–high MW</span>
                    <span role="columnheader" className={styles.status}>Status</span>
                </div>
                {models.map(model => (
                    <div key={model.id} role="row" className={styles.tableRow}>
                        <span role="cell" className={styles.model}>{model.name}</span>
                        <span role="cell" className={styles.count}>{model.count}</span>
                        <span role="cell" className={styles.height}>{number(model.height)}</span>
                        <span role="cell" className={styles.power}>{number(model.now, 1)} / {number(model.rated, 1)}</span>
                        <span role="cell" className={styles.power}>
                            {model.low == null || model.high == null ? unknown : `${number(model.low, 1)}–${number(model.high, 1)}`}
                        </span>
                        <span role="cell" className={`${styles.status} ${styles[model.status === "Storm stopped" ? "stopped" : model.status.toLowerCase()] ?? ""}`}>{model.status}</span>
                    </div>
                ))}
            </div>
        </section>
    );
}

export function ForecastControl() {
    const json = useValue(forecastBinding);
    const open = useValue(openBinding);
    const [noticeTitle, noticeText] = useValue(noticeBinding).split("\n");
    const forecast = useMemo(() => parseForecast(json), [json]);
    const tooltip = forecast.badge ? `${title} · Alert within 12 hours` : title;
    return (
        <div className={styles.control}>
            <Button className={styles.button} variant="floating" selected={open} onSelect={togglePanel}
                tooltipLabel={tooltip} aria-label={tooltip} aria-expanded={open}>
                {windIcon()}
                {forecast.badge && <span className={styles.badge} aria-hidden="true">!</span>}
            </Button>
            {noticeTitle && (
                <div className={styles.notice} role="status" onClick={dismissNotice}>
                    <div className={styles.noticeTitle}>{noticeTitle}</div>
                    <div>{noticeText}</div>
                </div>
            )}
            {open && (
                <Panel className={styles.panel} contentClassName={styles.content} header={title}
                    draggable={false} onClose={togglePanel} aria-label={title}>
                    {forecast.now == null ? (
                        <div className={styles.section} role="status">Reading city power and weather…</div>
                    ) : (
                        <>
                            {forecast.runMinute != null && forecast.nextRunMinute != null && (
                                <div className={styles.forecastUpdate}>
                                    {`Updated ${localClock(forecast.runMinute)} · Next update ${localClock(forecast.nextRunMinute)}${forecast.uncertain ? " · Less certain later" : ""}`}
                                </div>
                            )}
                            <Now now={forecast.now} fixedDaylight={forecast.fixedDaylight === true} />
                            {!forecast.empty && forecast.money && <Money money={forecast.money} />}
                            {forecast.empty ? (
                                <div className={styles.section}>This city has no wind turbines or solar power plants.</div>
                            ) : (
                                <Chart steps={forecast.chart ?? []} now={forecast.now} uncertain={forecast.uncertain === true} />
                            )}
                            <AlertList alerts={forecast.alerts ?? []} />
                            {!forecast.empty && <Turbines models={forecast.models ?? []} />}
                            <WindAtTurbineHeight prevailing={forecast.prevailing} rows={forecast.turbineHeights ?? []} />
                        </>
                    )}
                </Panel>
            )}
        </div>
    );
}
