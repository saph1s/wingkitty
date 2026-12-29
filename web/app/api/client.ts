import createClient from "openapi-fetch";
import type { components, paths } from "./schema";

export type ApiErrorResponse = components["schemas"]["ApiErrorResponse"];

export const apiClient = createClient<paths>({
  baseUrl: "",
  credentials: "include",
});

export function formatApiError(
  error: unknown,
  fallback = "Request failed",
): string {
  if (!error || typeof error !== "object") return fallback;

  const candidate = error as Partial<ApiErrorResponse> & {
    detail?: string;
    title?: string;
  };

  if (candidate.errors && typeof candidate.errors === "object") {
    const details = Object.entries(candidate.errors)
      .flatMap(([field, msgs]) =>
        Array.isArray(msgs) ? msgs.map((m) => `${field}: ${m}`) : [],
      )
      .filter(Boolean);
    if (details.length > 0) return details.join("; ");
  }

  return candidate.message || candidate.detail || candidate.title || fallback;
}

export function formatBytes(value: number | string | null | undefined): string {
  const bytes = Number(value ?? 0);
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 B";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let idx = 0;
  let current = bytes;
  while (current >= 1024 && idx < units.length - 1) {
    current /= 1024;
    idx++;
  }
  return `${current.toFixed(idx === 0 ? 0 : 1)} ${units[idx]}`;
}

export function formatNumber(
  value: number | string | null | undefined,
  locale?: string,
): string {
  const num = Number(value ?? 0);
  if (!Number.isFinite(num)) return "0";
  return new Intl.NumberFormat(locale).format(num);
}

export function formatDateTime(
  value: string | null | undefined,
  locale?: string,
): string {
  if (!value) return "—";
  const d = new Date(value);
  if (Number.isNaN(d.getTime())) return value;
  return d.toLocaleString(locale, {
    year: "numeric",
    month: "short",
    day: "numeric",
    hour: "2-digit",
    minute: "2-digit",
  });
}

export function formatShortDate(
  value: string | null | undefined,
  locale?: string,
): string {
  if (!value) return "—";
  const d = new Date(value);
  if (Number.isNaN(d.getTime())) return value;
  return d.toLocaleDateString(locale, {
    year: "numeric",
    month: "short",
    day: "numeric",
  });
}

export async function copyToClipboard(text: string): Promise<boolean> {
  if (typeof navigator !== "undefined" && navigator.clipboard?.writeText) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Fall through to legacy selection copy on non-secure corporate intranets
    }
  }

  if (typeof document === "undefined") return false;
  try {
    const textarea = document.createElement("textarea");
    textarea.value = text;
    textarea.setAttribute("readonly", "");
    textarea.style.position = "fixed";
    textarea.style.opacity = "0";
    document.body.appendChild(textarea);
    textarea.select();
    const ok = document.execCommand("copy");
    document.body.removeChild(textarea);
    return ok;
  } catch {
    return false;
  }
}
