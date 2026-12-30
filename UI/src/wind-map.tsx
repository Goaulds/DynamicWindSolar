import { bindTrigger, bindTriggerWithArgs, bindValue, useValue } from "cs2/api";
import { useLocalization } from "cs2/l10n";
import { Button, Tooltip } from "cs2/ui";
import type { ComponentType } from "react";
import styles from "./forecast.module.css";

const group = "dynamicWindSolar";
const infoviewId = "DynamicWindSolarWindMap";
const placementBinding = bindValue<boolean>(group, "windMapPlacementVisible", false);
const failedBinding = bindValue<boolean>(group, "windMapFailed", false);
const heightBinding = bindValue<number>(group, "windMapHeight", 75);
const rotorBinding = bindValue<number>(group, "windMapRotorHeight", 0);
const close = bindTrigger(group, "closeWindMapPlacement");
const selectHeight = bindTriggerWithArgs<[number]>(group, "selectWindMapHeight");

const heights = [32, 75, 145];
const stops = ["0", "20", "40", "60+"];

function useWindMapText() {
    const { translate } = useLocalization();
    return (key: string) => translate(`DynamicWindSolar.WINDMAP[${key}]`) ?? "";
}

function WindMapLegend() {
    const text = useWindMapText();
    return (
        <div className={styles.mapLegend}>
            <span>{text("Speed")}</span>
            <div className={styles.mapScale}>
                <div className={styles.mapGradient} aria-hidden="true" />
                <div className={styles.mapStops}>{stops.map(stop => <span key={stop}>{stop}</span>)}</div>
            </div>
            <div className={styles.mapShadow} aria-hidden="true" />
            <span>{text("Shadow")}</span>
        </div>
    );
}

export function WindMapPlacementLegend() {
    const placement = useValue(placementBinding);
    const rotor = useValue(rotorBinding);
    const text = useWindMapText();
    if (!placement) return null;

    return (
        <div className={styles.mapCompact}>
            <strong>{text("Title")}</strong>
            {rotor > 0 && <span>{text("Rotor").replace("{HEIGHT}", String(rotor))}</span>}
            <WindMapLegend />
            <Button className={styles.mapClose} variant="flat" onSelect={close}
                aria-label={text("Close")} tooltipLabel={text("Close")}>{text("CloseSymbol")}</Button>
        </div>
    );
}

function WindMapControls() {
    const failed = useValue(failedBinding);
    const height = useValue(heightBinding);
    const text = useWindMapText();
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
                        onSelect={() => selectHeight(value)}>{text("Metres").replace("{HEIGHT}", String(value))}</Button>
                ))}
            </div>
            <Tooltip tooltip={description} direction="right">
                <div><WindMapLegend /></div>
            </Tooltip>
        </div>
    );
}

export function withWindMapControls<T extends { infomode: { id: string } }>(Item: ComponentType<T>) {
    return (props: T) => props.infomode.id === infoviewId ? <WindMapControls /> : <Item {...props} />;
}
