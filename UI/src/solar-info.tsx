import { useLocalization } from "cs2/l10n";
import { getModule } from "cs2/modding";
import type { InfoRowProps, InfoSectionProps } from "cs2/ui";
import type { ComponentType, PropsWithChildren } from "react";

type Reading = number | null;

export interface SolarData {
    status: string;
    trackerStatus: string;
    sunHeight: Reading;
    cloudCover: Reading;
    cloudLoss: Reading;
    cloudLossPercent: Reading;
    snowCover: Reading;
    snowLoss: Reading;
    snowLossPercent: Reading;
    workerLoss: Reading;
    workerLossPercent: Reading;
    output: Reading;
    rated: Reading;
    average: Reading;
    max: Reading;
}

const shared = "game-ui/game/components/selected-info-panel/shared-components";
const unknown = "\u2013";

function reading(value: Reading, digits: number, unit = ""): string {
    return value == null ? unknown : `${value.toFixed(digits)}${unit}`;
}

function withPercent(value: string, percent: Reading): string {
    return percent == null ? value : `${value} (${reading(percent, 0, "%")})`;
}

export function SolarRows({ data, InfoRow, upgrade = false, outputTooltip }: {
    data: SolarData;
    InfoRow: ComponentType<InfoRowProps>;
    upgrade?: boolean;
    outputTooltip?: string;
}) {
    const { translate } = useLocalization();
    const label = (name: string) => translate(`DynamicWindSolar.SOLAR[${name}]`) ?? unknown;
    const digits = upgrade ? 2 : 1;
    const output = `${reading(data.output, digits)} / ${reading(data.rated, digits)} MW`;
    const percent = !upgrade && data.output != null && data.rated != null && data.rated > 0
        ? 100 * data.output / data.rated : null;

    return (
        <>
            <InfoRow left={label("Status")} right={data.status ? translate(data.status) ?? unknown : unknown} />
            {data.trackerStatus && <TrackerRow status={data.trackerStatus} InfoRow={InfoRow} />}
            <InfoRow left={label("SunHeight")} right={reading(data.sunHeight, 1, "\u00b0")} />
            <InfoRow left={label("CloudCover")} right={reading(data.cloudCover, 0, "%")} />
            <InfoRow left={label("CloudLoss")} right={withPercent(reading(data.cloudLoss, digits, " MW"), data.cloudLossPercent)} />
            {data.snowCover != null && <InfoRow left={label("SnowCover")} right={reading(data.snowCover, 0, "%")} />}
            {data.snowCover != null && data.snowCover > 1 && <InfoRow left={label("SnowLoss")}
                right={withPercent(reading(data.snowLoss, digits, " MW"), data.snowLossPercent)} />}
            {data.workerLoss != null && <InfoRow left={label("WorkerLoss")}
                right={withPercent(reading(data.workerLoss, digits, " MW"), data.workerLossPercent)} />}
            <InfoRow left={label("Output")} right={withPercent(output, percent)} tooltip={outputTooltip} />
            <InfoRow left={label(upgrade ? "UpgradeAverage" : "Average")} right={reading(data.average, digits, " MW")} />
            <InfoRow left={label(upgrade ? "UpgradeMax" : "Max")} right={reading(data.max, digits, " MW")} />
        </>
    );
}

export function TrackerRow({ status, InfoRow }: { status: string; InfoRow: ComponentType<InfoRowProps> }) {
    const { translate } = useLocalization();
    return <InfoRow left={translate("DynamicWindSolar.SOLAR[Tracker]") ?? "Sun tracking"}
        right={translate(status) ?? unknown} />;
}

export function SolarInfo(data: SolarData & { runningCost: Reading }) {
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

    return (
        <InfoSection disableFocus>
            <SolarRows data={data} InfoRow={InfoRow} />
            {data.runningCost != null && <InfoRow left={translate("DynamicWindSolar.SOLAR[RunningCost]") ?? unknown}
                right={reading(data.runningCost, 0, "%")} />}
        </InfoSection>
    );
}
