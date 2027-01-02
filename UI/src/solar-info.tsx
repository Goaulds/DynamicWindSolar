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

function SolarRows({ data, InfoRow }: {
    data: SolarData;
    InfoRow: ComponentType<InfoRowProps>;
}) {
    const { translate } = useLocalization();
    const label = (name: string) => translate(`DynamicWindSolar.SOLAR[${name}]`) ?? unknown;
    const digits = 1;
    const output = `${reading(data.output, digits)} / ${reading(data.rated, digits)} MW`;
    const percent = data.output != null && data.rated != null && data.rated > 0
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
            {data.workerLoss != null && <SolarWorkerLossRow data={data} InfoRow={InfoRow} digits={digits} />}
            <InfoRow left={label("Output")} right={withPercent(output, percent)} />
            <InfoRow left={label("Average")} right={reading(data.average, digits, " MW")} />
            <InfoRow left={label("Max")} right={reading(data.max, digits, " MW")} />
        </>
    );
}

function isNight(data: SolarData): boolean {
    return data.status === "DynamicWindSolar.SOLAR[Night]" || (data.sunHeight != null && data.sunHeight <= 0);
}

export function TurbineSolarSummary({ data, InfoRow, title, outputLabel, efficiencyLabel, outputTooltip }: {
    data: SolarData;
    InfoRow: ComponentType<InfoRowProps>;
    title: string;
    outputLabel: string;
    efficiencyLabel: string;
    outputTooltip?: string;
}) {
    const { translate } = useLocalization();
    const label = (name: string) => translate(`DynamicWindSolar.SOLAR[${name}]`) ?? unknown;
    const night = isNight(data);
    const output = `${reading(data.output, 2)} / ${reading(data.rated, 2)} MW`;
    const efficiency = night ? 0 : data.output != null && data.rated != null && data.rated > 0
        ? 100 * data.output / data.rated : null;
    const snowLoss = data.snowLoss != null && data.snowLoss > 0 ? data.snowLoss.toFixed(2) : null;

    return (
        <>
            <InfoRow uppercase left={title} right={data.status ? translate(data.status) ?? unknown : unknown} />
            {!night && <InfoRow subRow left={outputLabel} right={output} tooltip={outputTooltip} />}
            <InfoRow subRow left={efficiencyLabel} right={reading(efficiency, 0, "%")} />
            {!night && <InfoRow subRow left={label("CloudCover")} right={reading(data.cloudCover, 0, "%")} />}
            {snowLoss != null && <InfoRow subRow left={label("SnowLoss")}
                right={withPercent(snowLoss === "0.00" ? label("SmallSnowLoss") : `${snowLoss} MW`, data.snowLossPercent)} />}
            <InfoRow subRow left={label("Average")} right={reading(data.average, 2, " MW")} />
        </>
    );
}

export function TurbineSolarDetails({ data, InfoRow, trackerStatus, trackerGain }: {
    data: SolarData;
    InfoRow: ComponentType<InfoRowProps>;
    trackerStatus: string;
    trackerGain: Reading;
}) {
    const { translate } = useLocalization();
    const label = (name: string) => translate(`DynamicWindSolar.SOLAR[${name}]`) ?? unknown;
    const night = isNight(data);
    const digits = 2;
    const cloudLoss = data.cloudLoss?.toFixed(digits);
    const tracking = trackerStatus || data.trackerStatus;
    const peak = data.max == null || data.output == null ? data.max : Math.max(data.max, data.output);

    return (
        <>
            {!night && (
                <>
                    {tracking && <TrackerRow status={tracking} InfoRow={InfoRow} />}
                    {trackerGain != null && <InfoRow left={label("TrackerGain")} right={`+${reading(trackerGain, digits, " MW")}`} />}
                    <InfoRow left={label("SunHeight")} right={reading(data.sunHeight, 1, "\u00b0")} />
                    {cloudLoss != null && Number(cloudLoss) > 0 && <InfoRow left={label("CloudLoss")}
                        right={withPercent(`${cloudLoss} MW`, data.cloudLossPercent)} />}
                    {data.snowCover != null && <InfoRow left={label("SnowCover")} right={reading(data.snowCover, 0, "%")} />}
                </>
            )}
            <InfoRow left={label("UpgradeMax")} right={reading(peak, digits, " MW")} />
            {data.workerLoss != null && <SolarWorkerLossRow data={data} InfoRow={InfoRow} digits={digits} />}
        </>
    );
}

export function SolarWorkerLossRow({ data, InfoRow, digits }: {
    data: SolarData;
    InfoRow: ComponentType<InfoRowProps>;
    digits: number;
}) {
    const { translate } = useLocalization();
    return <InfoRow left={translate("DynamicWindSolar.SOLAR[WorkerLoss]") ?? unknown}
        right={withPercent(reading(data.workerLoss, digits, " MW"), data.workerLossPercent)} />;
}

function TrackerRow({ status, InfoRow }: { status: string; InfoRow: ComponentType<InfoRowProps> }) {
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
