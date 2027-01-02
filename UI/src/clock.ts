import { useLocalization } from "cs2/l10n";
import type { TimeFormat } from "cs2/l10n";

// Like UnitSystem, TimeFormat is available as a type but is not exported at runtime.
const twelveHours: TimeFormat.TwelveHours = 1;
const pad = (value: number) => value.toString().padStart(2, "0");
export const minutesPerDay = 1440;

export function formatClock(minute: number, timeFormat: TimeFormat, short = false): string {
    const time = ((Math.floor(minute) % minutesPerDay) + minutesPerDay) % minutesPerDay;
    const hour = Math.floor(time / 60);
    const minutes = time % 60;
    if (timeFormat !== twelveHours) return `${pad(hour)}:${pad(minutes)}`;
    const displayHour = hour % 12 || 12;
    const suffix = hour < 12 ? "AM" : "PM";
    if (short) return `${displayHour}${minutes === 0 ? "" : `:${pad(minutes)}`} ${suffix}`;
    return `${pad(displayHour)}:${pad(minutes)} ${suffix}`;
}

export function useClock() {
    const { timeFormat } = useLocalization().unitSettings;
    return {
        twelveHours: timeFormat === twelveHours,
        full: (minute: number) => formatClock(minute, timeFormat),
        axis: (minute: number) => formatClock(minute, timeFormat, true),
    };
}

export function forecastDay(minute: number, text: (key: string) => string): string {
    const day = Math.floor(minute / minutesPerDay);
    if (day === 0) return text("Today");
    if (day === 1) return text("Tomorrow");
    return text("DayPlus").replace("{DAY}", String(day));
}

export function forecastTime(minute: number, text: (key: string) => string, clock: (minute: number) => string): string {
    return `${forecastDay(minute, text)} ${clock(minute)}`;
}
