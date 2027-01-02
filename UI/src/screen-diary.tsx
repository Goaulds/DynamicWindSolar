import { bindTriggerWithArgs, bindValue, useValue } from "cs2/api";
import { useEffect, useLayoutEffect, useRef } from "react";
import type { RefObject } from "react";

const group = "dynamicWindSolar";
declare const DWS_TESTCONTROL: boolean;
export const screenDiaryBuild = typeof DWS_TESTCONTROL !== "undefined" && DWS_TESTCONTROL;
const forecast = screenDiaryBuild ? bindValue<string>(group, "forecast", "") : undefined;
const closedPanel = screenDiaryBuild ? bindValue<string>(group, "screenDiaryPanel", "") : undefined;
let send: ((payload: string) => void) | undefined;

function submit(payload: string) {
    send ??= bindTriggerWithArgs<[string]>(group, "screenDiaryUI");
    send(payload);
}

export function useScreenDiary() {
    return screenDiaryBuild && useValue(forecast!).startsWith('{"screenDiary":true,');
}

export function useClosedScreenPanel() {
    return screenDiaryBuild ? useValue(closedPanel!) : "";
}

export function screenPanelKey(...values: string[]) {
    return values.map(value => {
        let hash = 2166136261;
        for (let i = 0; i < value.length; i++) hash = Math.imul(hash ^ value.charCodeAt(i), 16777619);
        return (hash >>> 0).toString(16).padStart(8, "0");
    }).join("");
}

export function useScreenText(active: boolean, kind: string, text: string, title?: string, id?: number) {
    if (!screenDiaryBuild) return;
    useEffect(() => {
        if (active) submit(JSON.stringify({ kind, text, title, id }));
    }, [active, kind, text, title, id]);
}

export function ScreenDialogText({ kind, text, title }: { kind: string; text: string; title: string }) {
    if (!screenDiaryBuild) return null;
    useScreenText(true, kind, text, title);
    useEffect(() => () => submit(JSON.stringify({ kind, text: "" })), [kind]);
    return null;
}

export function useScreenPanelText(active: boolean, panel: RefObject<HTMLDivElement>, key: string,
    alerts: string, details: boolean, addOns: boolean, twelveHours: boolean, unitSystem: number) {
    if (!screenDiaryBuild) return;
    useEffect(() => {
        if (!active) return;
        const read = () => {
            const element = panel.current;
            if (!element) return;
            const bands = Array.from(element.querySelectorAll<HTMLElement>("[data-screen-band]")).flatMap(label => {
                if (window.getComputedStyle(label).visibility === "hidden") return [];
                const chosen = Array.from(label.querySelectorAll<HTMLElement>("[data-label-full], [data-label-short]"))
                    .find(variant => window.getComputedStyle(variant).display !== "none");
                return chosen ? [{ index: Number(label.dataset.screenBand), text: chosen.textContent ?? "" }] : [];
            });
            submit(JSON.stringify({ kind: "panelDom", key, alerts, bands, twelveHours, imperial: unitSystem === 1,
                details, addOns, text: (element.innerText ?? element.textContent ?? "").slice(0, 7000) }));
        };
        let frame = window.requestAnimationFrame(read);
        const resize = () => {
            window.cancelAnimationFrame(frame);
            frame = window.requestAnimationFrame(read);
        };
        window.addEventListener("resize", resize);
        return () => {
            window.cancelAnimationFrame(frame);
            window.removeEventListener("resize", resize);
        };
    }, [active, panel, key, alerts, details, addOns, twelveHours, unitSystem]);
}

export function useScreenTip(tip: RefObject<HTMLElement>, kind: string, text: string) {
    if (!screenDiaryBuild) return;
    useLayoutEffect(() => {
        if (!text) return;
        let visible = false;
        const check = () => {
            const element = tip.current;
            if (!element) return;
            const rect = element.getBoundingClientRect();
            const shown = rect.width > 0 && rect.height > 0 && rect.bottom > 0 &&
                rect.top < window.innerHeight && window.getComputedStyle(element).visibility === "visible";
            if (shown || visible) submit(JSON.stringify({ kind, text: shown ? text : "" }));
            visible = shown;
        };
        check();
        const frame = window.requestAnimationFrame(check);
        const timer = window.setInterval(check, 250);
        return () => {
            window.cancelAnimationFrame(frame);
            window.clearInterval(timer);
            if (visible) submit(JSON.stringify({ kind, text: "" }));
        };
    }, [tip, kind, text]);
}

export function ScreenMapTip({ text }: { text: string }) {
    const tip = useRef<HTMLSpanElement>(null);
    useScreenTip(tip, "windMap", text);
    if (!screenDiaryBuild) return <>{text}</>;
    return <span ref={tip}>{text}</span>;
}
