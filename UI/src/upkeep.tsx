import { bindValue, useValue } from "cs2/api";
import type { ComponentType } from "react";

interface UpkeepItem {
    price: number;
    titleId: string;
}

// The amount the running-cost setting takes off the selected plant and its upgrades. Zero leaves the row unchanged.
const savingBinding = bindValue<number>("dynamicWindSolar", "upkeepSaving", 0);

// The city pays one sum, so every maintenance line is reduced by the same percentage. Wages have no title and stay unchanged.
export function withRunningCost(Original: ComponentType<any>): ComponentType<any> {
    return function UpkeepWithRunningCost(props: any) {
        const saving = useValue(savingBinding);
        if (!saving || !Array.isArray(props.upkeeps) || typeof props.total !== "number") return <Original {...props} />;

        const isMaintenance = (item: UpkeepItem) => !!item.titleId && typeof item.price === "number";
        const base = props.upkeeps.filter(isMaintenance).reduce((sum: number, item: UpkeepItem) => sum + item.price, 0);
        if (base <= 0) return <Original {...props} />;

        const share = Math.max(0, 1 - saving / base);
        let total = props.total;
        const upkeeps = props.upkeeps.map((item: UpkeepItem) => {
            if (!isMaintenance(item)) return item;
            const price = Math.round(item.price * share);
            total += price - item.price;
            return { ...item, price };
        });
        return <Original {...props} upkeeps={upkeeps} total={total} />;
    };
}
