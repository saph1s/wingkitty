<script setup lang="ts">
import {
  VisArea,
  VisAxis,
  VisCrosshair,
  VisLine,
  VisTooltip,
  VisXYContainer,
} from "@unovis/vue";
import { formatBytes, formatNumber } from "~/api/client";

export interface DownloadPoint {
  dayIndex: number;
  day: string;
  label: string;
  downloads: number;
  bytesTransferred: number;
}

const props = defineProps<{
  data: DownloadPoint[];
}>();

const { t, locale } = useI18n();

const hasActivity = computed(() => props.data.some((pt) => pt.downloads > 0));

const maxDownloads = computed(() =>
  props.data.reduce((max, pt) => Math.max(max, pt.downloads), 0),
);

const yDomain = computed<[number, number]>(() => {
  const max = maxDownloads.value;
  if (max <= 4) return [0, 4];
  return [0, Math.ceil(max * 1.15)];
});

const x = (d: DownloadPoint) => d.dayIndex;
const y = (d: DownloadPoint) => d.downloads;

const xTickFormat = (value: number) => {
  const idx = Math.round(value);
  if (Math.abs(value - idx) > 0.01) return "";
  return props.data[idx]?.label ?? "";
};

const yTickFormat = (value: number) => {
  if (!Number.isInteger(value)) return "";
  return formatNumber(value, locale.value);
};

function tooltipTemplate(d: DownloadPoint): string {
  const count = formatNumber(d.downloads, locale.value);
  const bytes =
    d.bytesTransferred > 0 ? ` · ${formatBytes(d.bytesTransferred)}` : "";
  return `<div style="font-family:var(--font-mono);font-size:12px;line-height:1.4">
    <div style="opacity:0.7;margin-bottom:2px">${d.day}</div>
    <div style="font-weight:500;font-variant-numeric:tabular-nums">${count}${bytes}</div>
  </div>`;
}
</script>

<template>
  <div v-if="!hasActivity" class="flex h-64 items-center justify-center">
    <UEmpty
      variant="naked"
      icon="i-lucide-activity"
      :title="t('dashboard.downloadsEmptyTitle')"
      :description="t('dashboard.downloadsEmptyDesc')"
    />
  </div>

  <div v-else data-wk-chart class="h-64 w-full">
    <VisXYContainer
      :data="data"
      :height="256"
      :duration="180"
      :y-domain="yDomain"
      :padding="{ top: 12, right: 12, bottom: 4, left: 4 }"
    >
      <VisArea :x="x" :y="y" color="var(--ui-primary)" :opacity="0.14" />
      <VisLine :x="x" :y="y" color="var(--ui-primary)" :line-width="2" />
      <VisAxis
        type="x"
        :tick-format="xTickFormat"
        :num-ticks="Math.min(6, Math.max(2, data.length))"
        :grid-line="false"
      />
      <VisAxis
        type="y"
        :tick-format="yTickFormat"
        :num-ticks="4"
        :domain-line="false"
      />
      <VisCrosshair :template="tooltipTemplate" color="var(--ui-primary)" />
      <VisTooltip />
    </VisXYContainer>
  </div>
</template>
