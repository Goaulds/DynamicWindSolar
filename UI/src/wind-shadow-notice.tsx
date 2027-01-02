import { bindTrigger, bindValue, useValue } from "cs2/api";
import { game } from "cs2/bindings";
import { useLocalization } from "cs2/l10n";
import { Button, Panel } from "cs2/ui";
import { useEffect, useState } from "react";
import styles from "./forecast.module.css";
import { ScreenDialogText, useScreenDiary } from "./screen-diary";
import { WhatsNewNotice } from "./whats-new";

const group = "dynamicWindSolar";
const notice = bindValue<string>(group, "windShadowNotice", "");
const balanceNotice = bindValue<boolean>(group, "windBalanceNotice", false);
const whatsNewPending = bindValue<boolean>(group, "whatsNewPending", false);
const showBalanceNotice = bindTrigger(group, "showWindBalanceNotice");
const closeBalance = bindTrigger(group, "closeWindBalanceNotice");
const keep = bindTrigger(group, "keepWindShadow");
const turnOff = bindTrigger(group, "turnWindShadowOff");

const dialogs = "[role='dialog'], [role='alertdialog'], [aria-modal='true'], dialog[open]";
const panelClass = /(?:^|\s)(?:panel|draggablePanel|window)(?:[-_][\w-]+)?(?:\s|$)/;

function otherWindowOpen() {
    const centerX = window.innerWidth / 2;
    const centerY = window.innerHeight / 2;
    const candidates = document.querySelectorAll(`${dialogs}, [class*="panel"], [class*="Panel"], [class*="window"]`);
    return Array.from(candidates).some(element => {
        const dialog = element.matches(dialogs);
        if (!dialog && !panelClass.test(element.getAttribute("class") ?? "")) return false;
        const rect = element.getBoundingClientRect();
        if (!rect.width || !rect.height || rect.right <= 0 || rect.bottom <= 0 ||
            rect.left >= 2 * centerX || rect.top >= 2 * centerY) return false;
        if (!dialog && (rect.left > centerX || rect.right < centerX ||
            rect.top > centerY || rect.bottom < centerY)) return false;
        const { visibility } = window.getComputedStyle(element);
        if (visibility === "hidden" || visibility === "collapse") return false;
        for (let parent: Element | null = element; parent && parent !== document.body; parent = parent.parentElement) {
            if (window.getComputedStyle(parent).opacity === "0") return false;
        }
        return true;
    });
}

export function WindShadowNotice() {
    const impact = useValue(notice);
    const showBalance = useValue(balanceNotice);
    const showNews = useValue(whatsNewPending);
    const blockingPanel = useValue(game.blockingPanelActive$);
    const panelPosition = useValue(game.activePanelPosition$);
    const screen = useValue(game.activeGameScreen$);
    const { translate } = useLocalization();
    const pending = showBalance ? "balance" : impact ? "shadow" : null;
    const blocked = blockingPanel || panelPosition === game.LayoutPosition.Center || screen !== game.GameScreen.main;
    const [visible, setVisible] = useState<typeof pending>(null);

    useEffect(() => {
        setVisible(null);
        if (!pending || blocked) return;

        // Let windows mounted during the same load settle before opening the notice.
        let clearSince = Date.now();
        const timer = window.setInterval(() => {
            const now = Date.now();
            if (otherWindowOpen()) {
                clearSince = now;
            } else if (now - clearSince >= 750) {
                window.clearInterval(timer);
                setVisible(pending);
            }
        }, 150);
        return () => window.clearInterval(timer);
    }, [pending, blocked]);

    useEffect(() => {
        if (!blocked && pending === "balance" && visible === pending) showBalanceNotice();
    }, [visible, pending, blocked]);

    const screenDiary = useScreenDiary();
    const shown = !blocked && visible === pending ? visible : null;
    if (!shown) return showNews && !pending && !blocked ? <WhatsNewNotice /> : null;
    const text = (key: string, fallback: string) => translate(`DynamicWindSolar.NOTICE[${key}]`, fallback) ?? fallback;
    if (shown === "balance") {
        const title = text("BalanceTitle", "Wind balance");
        const message = text("BalanceMessage", "Turbines now get windy and quiet days. It is normal that they do not run at full power all day. See Options > Wind balance.");
        return (
            <div className={styles.updateBackdrop}>
                {screenDiary && <ScreenDialogText kind="balanceDialog" title={title} text={message} />}
                <Panel className={styles.updatePanel} contentClassName={styles.updateContent}
                    header={<span className={styles.updateTitle}>{title}</span>}
                    draggable={false} onClose={closeBalance} allowFocusExit={true} role="dialog" aria-label={title}>
                    <p>{message}</p>
                </Panel>
            </div>
        );
    }
    const title = text("Title", "IMPORTANT: less wind power");
    const loss = impact === "calm"
        ? text("Calm", "The loss depends on wind speed and direction.")
        : text("Impact", "In this city right now: {LOSS}").replace("{LOSS}", impact);
    const intro = text("Intro", "Version 1.2 adds wind shadow. Turbines standing behind each other now get less wind.");
    const windSpeed = text("WindSpeed", "The loss is highest in light wind and close to zero in strong wind.");
    const advice = text("Advice", "Check your power supply, or spread your turbines out.");
    const options = text("Options", "You can change this at any time in Options.");
    return (
        <div className={styles.updateBackdrop}>
            {screenDiary && <ScreenDialogText kind="shadowDialog" title={title} text={[intro, loss, windSpeed, advice, options].join("\n")} />}
            <Panel className={styles.updatePanel} contentClassName={styles.updateContent}
                header={<span className={styles.updateTitle}>{title}</span>}
                draggable={false} onClose={keep} allowFocusExit={true} role="dialog" aria-label={title}>
                <p>{intro}</p>
                <p><strong>{loss}</strong></p>
                <p>{windSpeed}</p>
                <p>{advice}</p>
                <div className={styles.updateActions}>
                    <Button className={`${styles.updateAction} ${styles.updatePrimary}`} variant="flat"
                        onSelect={keep}>{text("Keep", "Keep wind shadow")}</Button>
                    <Button className={`${styles.updateAction} ${styles.updateSecondary}`} variant="flat"
                        onSelect={turnOff}>{text("Disable", "Turn it off")}</Button>
                </div>
                <p className={styles.secondary}>{options}</p>
            </Panel>
        </div>
    );
}
