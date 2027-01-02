import { bindTrigger, bindTriggerWithArgs, bindValue, useValue } from "cs2/api";
import { useLocalization } from "cs2/l10n";
import { Button, Tooltip } from "cs2/ui";
import type { ComponentType } from "react";
import styles from "./forecast.module.css";
import { useUnits } from "./units";
import { ScreenMapTip, useScreenDiary } from "./screen-diary";

const group = "dynamicWindSolar";
const infoviewId = "DynamicWindSolarWindMap";
const placementBinding = bindValue<boolean>(group, "windMapPlacementVisible", false);
const failedBinding = bindValue<boolean>(group, "windMapFailed", false);
const heightBinding = bindValue<number>(group, "windMapHeight", 75);
const displayedHeightBinding = bindValue<number>(group, "windMapDisplayedHeight", 0);
const rotorBinding = bindValue<number>(group, "windMapRotorHeight", 0);
const averageBinding = bindValue<boolean>(group, "windMapAverage", false);
const annualStopsBinding = bindValue<string>(group, "windMapAverageStops", "");
const paletteBinding = bindValue<string>(group, "windMapPalette", "");
const close = bindTrigger(group, "closeWindMapPlacement");
const selectHeight = bindTriggerWithArgs<[number]>(group, "selectWindMapHeight");
const selectMode = bindTriggerWithArgs<[number]>(group, "selectWindMapMode");

const heights = [32, 75, 145];
const speedStops = [10, 25, 35, 45];
const speedPlace = (speed: number) => `${5 + 90 * (speed - speedStops[0]) / (speedStops[3] - speedStops[0])}%`;

function useWindMapText() {
    const { translate } = useLocalization();
    return (key: string) => translate(`DynamicWindSolar.WINDMAP[${key}]`) ?? "";
}

function WindMapLegend({ compact = false }: { compact?: boolean }) {
    const text = useWindMapText();
    const units = useUnits();
    const average = useValue(averageBinding);
    const annualStops = useValue(annualStopsBinding);
    const palette = useValue(paletteBinding);
    const [blue, teal, amber, red, shadow] = palette.split(",");
    const windColors = palette ? [blue, teal, amber, red] : [];
    const ticks = average
        ? (annualStops ? annualStops.split(",").map((label, index) => ({ label: Number(label), left: `${25 * (index + 1)}%` })) : [])
        : speedStops.map(units.speedTick).map(({ label, kmh }) => ({ label, left: speedPlace(kmh) }));
    const gradient = palette ? `linear-gradient(to right, ${windColors.map((color, i) =>
        `${color} ${speedPlace(speedStops[i])}`).join(", ")})` : undefined;
    return (
        <div className={compact ? styles.mapLegend : styles.mapPanelLegend}>
            <div className={styles.mapModeButtons}>
                <Button className={styles.mapButton} variant="flat" selected={!average} aria-pressed={!average}
                    onSelect={() => selectMode(0)}>{text("Now")}</Button>
                <Button className={styles.mapButton} variant="flat" selected={average} aria-pressed={average}
                    onSelect={() => selectMode(1)}>{text("Average")}</Button>
            </div>
            <div className={styles.mapLegendRow}>
                <span>{average ? text("YearlyOutput") : text("Speed").replace("{UNIT}", units.speedUnit)}</span>
                <div className={styles.mapScale}>
                    {average ? <div className={styles.mapAnnualBlocks} aria-hidden="true">
                        {windColors.map(color =>
                            <div key={color} className={styles.mapAnnualBlock} style={{ backgroundColor: color }} />)}
                    </div> : <div className={styles.mapGradient} style={{ backgroundImage: gradient }} aria-hidden="true" />}
                    <div className={styles.mapStops}>
                        {ticks.map(({ label, left }) => <span key={label} style={{ left }}>{label}</span>)}
                    </div>
                </div>
            </div>
            <div className={styles.mapLegendRow}>
                <div className={styles.mapShadow} style={{ backgroundColor: shadow }} aria-hidden="true" />
                <span>{text("Shadow")}</span>
            </div>
        </div>
    );
}

export function WindMapPlacementLegend() {
    const placement = useValue(placementBinding);
    const rotor = useValue(rotorBinding);
    const text = useWindMapText();
    const units = useUnits();
    if (!placement) return null;

    return (
        <div className={styles.mapCompact}>
            <strong>{text("Title")}</strong>
            {rotor > 0 && <span>{text("Rotor").replace("{HEIGHT}", units.length(rotor))}</span>}
            <WindMapLegend compact />
            <Button className={styles.mapClose} variant="flat" onSelect={close}
                aria-label={text("Close")} tooltipLabel={text("Close")}>{text("CloseSymbol")}</Button>
        </div>
    );
}

function WindMapControls() {
    const screenDiary = useScreenDiary();
    const failed = useValue(failedBinding);
    const height = useValue(heightBinding);
    const displayedHeight = useValue(displayedHeightBinding);
    const text = useWindMapText();
    const units = useUnits();
    const { translate } = useLocalization();
    if (failed) return <div role="status">{text("Unavailable")}</div>;

    const description = translate(`Infoviews.INFOMODE_TOOLTIP[${infoviewId}]`);
    return (
        <div>
            <div className={styles.mapButtons}>
                <span>{text("Height")}</span>
                {heights.map(value => (
                    <Button key={value} className={styles.mapButton} variant="flat"
                        selected={height === value} aria-pressed={height === value}
                        onSelect={() => selectHeight(value)}>{units.length(value)}</Button>
                ))}
            </div>
            {displayedHeight > 0 && displayedHeight !== height &&
                <div role="status">{text("UpdatingHeight").replace("{HEIGHT}", units.length(displayedHeight))}</div>}
            <Tooltip tooltip={screenDiary && description ? <ScreenMapTip text={description} /> : description} direction="right">
                <div><WindMapLegend /></div>
            </Tooltip>
        </div>
    );
}

export function withWindMapControls<T extends { infomode: { id: string } }>(Item: ComponentType<T>) {
    return (props: T) => props.infomode.id === infoviewId ? <WindMapControls /> : <Item {...props} />;
}
