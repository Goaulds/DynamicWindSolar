import { bindTrigger, bindTriggerWithArgs, bindValue, useValue } from "cs2/api";
import { game, selectedInfo } from "cs2/bindings";
import { useLocalization } from "cs2/l10n";
import { Button } from "cs2/ui";
import { useEffect, useRef, useState } from "react";
import type { SyntheticEvent } from "react";
import { ScreenDialogText, useScreenDiary } from "./screen-diary";
import styles from "./whats-new.module.css";

const group = "dynamicWindSolar";
const forecastOpen = bindValue<boolean>(group, "panelOpen", false);
const placementOpen = bindValue<boolean>(group, "windMapPlacementVisible", false);
const dismiss = bindTrigger(group, "dismissWhatsNew");
const openModPage = bindTrigger(group, "openWhatsNewModPage");
const reportShown = bindTrigger(group, "whatsNewShown");
const setHovered = bindTriggerWithArgs<[boolean]>(group, "setWhatsNewHovered");
const interactive = "button, [role='button'], a, [role='dialog'], [role='alertdialog'], [aria-modal='true']";
const blockers = `${interactive}, [class*='panel'], [class*='Panel'], [class*='window'], [class*='hirper']`;
const windowClass = /(?:^|\s)(?:panel|draggablePanel|window|chirperPanel|chirperPanelChirps)(?:[-_][\w-]+)?(?:\s|$)/i;

function cardSpaceIsClear(card: HTMLElement) {
    const bounds = card.getBoundingClientRect();
    if (bounds.width === 0 || bounds.height === 0 || bounds.bottom > window.innerHeight) return false;

    return !Array.from(document.querySelectorAll(blockers)).some(element => {
        if (card.contains(element) || element.contains(card)) return false;
        if (!element.matches(interactive) && !windowClass.test(element.getAttribute("class") ?? "")) return false;
        const rect = element.getBoundingClientRect();
        if (rect.width <= 0 || rect.height <= 0 || rect.right <= bounds.left ||
            rect.left >= bounds.right || rect.bottom <= bounds.top || rect.top >= bounds.bottom) return false;
        const visibility = window.getComputedStyle(element).visibility;
        if (visibility === "hidden" || visibility === "collapse") return false;
        for (let parent: Element | null = element; parent && parent !== document.body; parent = parent.parentElement) {
            if (window.getComputedStyle(parent).opacity === "0") return false;
        }
        return true;
    });
}

export function WhatsNewNotice() {
    const gamePanel = useValue(game.activeGamePanel$);
    const selection = useValue(selectedInfo.activeSelection$);
    const forecast = useValue(forecastOpen);
    const placement = useValue(placementOpen);
    return gamePanel || selection || forecast || placement ? null : <WhatsNewCard />;
}

function words(text: string, className = "") {
    return text.split(/\s+/).filter(Boolean).map((word, index) =>
        <span className={`${styles.word} ${className}`} key={index}>{word}</span>);
}

function stopMouseEvent(event: SyntheticEvent) {
    event.stopPropagation();
}

function WhatsNewCard() {
    const { translate } = useLocalization();
    const screenDiary = useScreenDiary();
    const card = useRef<HTMLElement>(null);
    const [visible, setVisible] = useState(false);

    useEffect(() => {
        let clearSince: number | undefined;
        let shown = false;
        const check = () => {
            const now = Date.now();
            clearSince = card.current && cardSpaceIsClear(card.current) ? clearSince ?? now : undefined;
            const show = clearSince !== undefined && now - clearSince >= 750;
            if (show !== shown) {
                shown = show;
                setVisible(show);
            }
        };
        // Check the card's space for other mods' panels and HUD items without game bindings.
        check();
        const timer = window.setInterval(check, 250);
        window.addEventListener("resize", check);
        return () => {
            window.clearInterval(timer);
            window.removeEventListener("resize", check);
        };
    }, []);

    useEffect(() => {
        if (!visible) return;
        reportShown();
        return () => setHovered(false);
    }, [visible]);

    const text = (key: string) => translate(`DynamicWindSolar.WHATS_NEW[${key}]`) ?? "";
    const title = text("Title");
    const modName = text("ModName");
    const rows = [
        { key: "Wind", template: text("Wind"), marker: "{BALANCED_WIND}", highlight: text("BalancedWind") },
        { key: "Panels", template: text("Panels"), marker: "{WIND_GOAL}", highlight: text("WindGoal") },
        { key: "WindChoice", template: text("WindChoice"), marker: "{CLASSIC}", highlight: text("Classic") },
    ];
    const open = text("OpenModPage");
    const gotIt = text("GotIt");
    const support = text("Support");

    return (
        <aside ref={card} className={visible ? styles.card : `${styles.card} ${styles.waiting}`}
            aria-labelledby="dws-whats-new-title" aria-hidden={!visible}
            onMouseEnter={() => visible && setHovered(true)} onMouseLeave={() => setHovered(false)}
            onMouseDown={stopMouseEvent} onMouseUp={stopMouseEvent} onClick={stopMouseEvent}
            onWheel={stopMouseEvent}>
            {visible && screenDiary && <ScreenDialogText kind="whatsNew" title={title}
                text={[modName, ...rows.map(({ template, marker, highlight }) => template.replace(marker, highlight)),
                    open, gotIt, support].join("\n")} />}
            <header className={styles.header}>
                <h1 className={styles.title} id="dws-whats-new-title">{title}</h1>
                <span className={styles.small}>{modName}</span>
            </header>
            <div className={styles.text}>
                {rows.map(({ key, template, marker, highlight }) => {
                    const [before, after] = template.split(marker);
                    // The game lays out mixed inline text as one unbroken row, so every word is its own item.
                    return <p key={key}>
                        {words(before)}
                        {after !== undefined && words(highlight, styles.classic)}
                        {after !== undefined && words(after)}
                    </p>;
                })}
            </div>
            <footer className={styles.footer}>
                <div className={styles.actions}>
                    <Button className={`${styles.action} ${styles.openPage}`} as="div" variant="flat"
                        disabled={!visible} onSelect={openModPage}>{open}</Button>
                    <Button className={`${styles.action} ${styles.dismiss}`} as="div" variant="flat"
                        disabled={!visible} onSelect={dismiss}>{gotIt}</Button>
                </div>
                <p className={styles.small}>{support}</p>
            </footer>
        </aside>
    );
}
