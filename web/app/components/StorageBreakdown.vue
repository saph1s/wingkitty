<script setup lang="ts">
import { formatBytes, formatNumber } from "~/api/client";

const props = defineProps<{
  physicalBytes: number;
  logicalBytes: number;
  savedBytes: number;
  uniqueBlobs: number;
}>();

const { t, locale } = useI18n();

const totalBytes = computed(() =>
  Math.max(props.logicalBytes, props.physicalBytes + props.savedBytes),
);

const savedPercent = computed(() => {
  if (totalBytes.value <= 0 || props.savedBytes <= 0) return 0;
  return Math.min(
    100,
    Math.round((props.savedBytes / totalBytes.value) * 1000) / 10,
  );
});

const physicalWidthPercent = computed(() => {
  if (totalBytes.value <= 0) return 0;
  return Math.max(
    props.physicalBytes > 0 ? 4 : 0,
    Math.round((props.physicalBytes / totalBytes.value) * 1000) / 10,
  );
});

const savedWidthPercent = computed(() => {
  if (totalBytes.value <= 0 || props.savedBytes <= 0) return 0;
  return Math.max(0, 100 - physicalWidthPercent.value);
});
</script>

<template>
  <div class="space-y-4">
    <div class="flex items-baseline justify-between gap-2">
      <span class="text-xs text-muted">
        {{
          t("dashboard.storageBlobsCount", {
            count: formatNumber(uniqueBlobs, locale),
          })
        }}
      </span>
      <span
        class="font-mono text-xs font-medium tabular-nums"
        :class="savedPercent > 0 ? 'text-success' : 'text-muted'"
      >
        {{ t("dashboard.storageSavedPercent", { percent: savedPercent }) }}
      </span>
    </div>

    <div class="flex h-2.5 w-full overflow-hidden rounded-full bg-accented">
      <div
        v-if="physicalWidthPercent > 0"
        class="h-full bg-primary transition-[width] duration-300 ease-out"
        :style="{ width: `${physicalWidthPercent}%` }"
      />
      <div
        v-if="savedWidthPercent > 0"
        class="h-full bg-success transition-[width] duration-300 ease-out"
        :style="{ width: `${savedWidthPercent}%` }"
      />
    </div>

    <dl class="space-y-2 text-xs">
      <div class="flex items-center justify-between gap-4">
        <dt class="flex items-center gap-2 text-muted">
          <span class="size-2 shrink-0 rounded-full bg-primary" />
          {{ t("dashboard.physicalLabel") }}
        </dt>
        <dd class="font-mono font-medium text-highlighted tabular-nums">
          {{ formatBytes(physicalBytes) }}
        </dd>
      </div>

      <div class="flex items-center justify-between gap-4">
        <dt class="flex items-center gap-2 text-muted">
          <span class="size-2 shrink-0 rounded-full bg-success" />
          {{ t("dashboard.savedLabel") }}
        </dt>
        <dd class="font-mono font-medium text-success tabular-nums">
          {{ formatBytes(savedBytes) }}
        </dd>
      </div>

      <div
        class="flex items-center justify-between gap-4 border-t border-default pt-2"
      >
        <dt class="text-muted">{{ t("dashboard.logicalLabel") }}</dt>
        <dd class="font-mono text-toned tabular-nums">
          {{ formatBytes(totalBytes) }}
        </dd>
      </div>
    </dl>
  </div>
</template>
