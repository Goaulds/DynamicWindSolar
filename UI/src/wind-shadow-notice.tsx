import { bindTrigger, bindValue, useValue } from "cs2/api";
import { useLocalization } from "cs2/l10n";
import { Button, Panel } from "cs2/ui";
import styles from "./forecast.module.css";

const group = "dynamicWindSolar";
const notice = bindValue<string>(group, "windShadowNotice", "");
const keep = bindTrigger(group, "keepWindShadow");
const turnOff = bindTrigger(group, "turnWindShadowOff");

export function WindShadowNotice() {
    const impact = useValue(notice);
    const { translate } = useLocalization();
    if (!impact) return null;

    const text = (key: string, fallback: string) => translate(`DynamicWindSolar.NOTICE[${key}]`, fallback) ?? fallback;
    const title = text("Title", "IMPORTANT: less wind power");
    const loss = impact === "calm"
        ? text("Calm", "The loss depends on wind speed and direction.")
        : text("Impact", "In this city right now: {LOSS}").replace("{LOSS}", impact);

    return (
        <div className={styles.updateBackdrop}>
            <Panel className={styles.updatePanel} contentClassName={styles.updateContent}
                header={<span className={styles.updateTitle}>{title}</span>}
                draggable={false} onClose={keep} allowFocusExit={true} role="dialog" aria-label={title}>
                <p>{text("Intro", "Version 1.2 adds wind shadow. Turbines standing behind each other now get less wind.")}</p>
                <p><strong>{loss}</strong></p>
                <p>{text("WindSpeed", "The loss is highest in light wind and close to zero in strong wind.")}</p>
                <p>{text("Advice", "Check your power supply, or spread your turbines out.")}</p>
                <div className={styles.updateActions}>
                    <Button className={`${styles.updateAction} ${styles.updatePrimary}`} variant="flat"
                        onSelect={keep}>{text("Keep", "Keep wind shadow")}</Button>
                    <Button className={`${styles.updateAction} ${styles.updateSecondary}`} variant="flat"
                        onSelect={turnOff}>{text("Disable", "Turn it off")}</Button>
                </div>
                <p className={styles.secondary}>{text("Options", "You can change this at any time in Options.")}</p>
            </Panel>
        </div>
    );
}
