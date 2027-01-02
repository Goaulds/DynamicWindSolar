import { useLayoutEffect, useRef } from "react";
import type { ComponentType } from "react";

export function formatBatteryDuration(text: string, precedingText = ""): string {
    return text.replace(/\b(\d+):([0-5]\d)\b/g, (value, hours, minutes, offset: number) => {
        const prefix = precedingText + " " + text.slice(0, offset);
        if (!/\b(?:full|empty|runs? out)\s+in\s*$/i.test(prefix)) return value;
        const h = Number(hours);
        const min = Number(minutes);
        return h === 0 ? `${min} min` : min === 0 ? `${h} h` : `${h} h ${min} min`;
    });
}

export function withBatteryDuration(Original: ComponentType<any>): ComponentType<any> {
    return function BatteryWithDuration(props: any) {
        const start = useRef<HTMLDivElement>(null);
        const end = useRef<HTMLDivElement>(null);
        useLayoutEffect(() => {
            // The native section owns its rows. Walk only the nodes between the hidden markers.
            let precedingText = "";
            function format(node: Node) {
                if (node.nodeType === 3 && node.nodeValue != null) {
                    const value = node.nodeValue;
                    const duration = formatBatteryDuration(value, precedingText);
                    if (duration !== value) node.nodeValue = duration;
                    precedingText = (precedingText + " " + value).slice(-24);
                    return;
                }
                for (let child = node.firstChild; child; child = child.nextSibling)
                    format(child);
            }
            for (let node = start.current?.nextSibling; node && node !== end.current; node = node.nextSibling)
                format(node);
        });
        return <>
            <div ref={start} style={{ display: "none" }} />
            <Original {...props} />
            <div ref={end} style={{ display: "none" }} />
        </>;
    };
}
