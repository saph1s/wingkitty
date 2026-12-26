<script setup lang="ts">
import {apiClient} from "~/api/client";
import type {components} from "~/api/schema";
import type {DownloadPoint} from "~/components/DownloadsChart.vue";

type SystemInfo = components["schemas"]["SystemInfoResponse"];

const {t} = useI18n();

const systemInfo = ref<SystemInfo | null>(null);
const apiError = ref(false);

const sampleDownloads: DownloadPoint[] = Array.from({length: 14}, (_, i) => ({
  dayIndex: i,
  label: `D-${13 - i}`,
  downloads: 0,
}));

onMounted(async () => {
  try {
    const {data, error} = await apiClient.GET("/api/v1/system/info");
    if (error || !data) {
      apiError.value = true;
      return;
    }
    systemInfo.value = data;
  } catch {
    apiError.value = true;
  }
});
</script>

<template>
  <div class="mx-auto max-w-6xl space-y-6">
    <div>
      <h1 class="text-2xl font-bold tracking-tight">
        {{ t("dashboard.title") }}
      </h1>
      <p class="text-sm text-muted">
        {{ t("dashboard.subtitle") }}
      </p>
    </div>

    <UAlert
      v-if="apiError"
      color="warning"
      variant="subtle"
      icon="i-lucide-triangle-alert"
      :description="t('dashboard.apiUnavailable')"
    />

    <div class="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
      <UCard>
        <div class="text-xs font-medium text-muted">
          {{ t("dashboard.storageProvider") }}
        </div>
        <div class="mt-1 text-xl font-semibold">
          {{ systemInfo?.storageProvider ?? "—" }}
        </div>
      </UCard>

      <UCard>
        <div class="text-xs font-medium text-muted">
          {{ t("dashboard.deliveryMode") }}
        </div>
        <div class="mt-1 text-xl font-semibold">
          {{ systemInfo?.deliveryMode ?? "—" }}
        </div>
      </UCard>

      <UCard>
        <div class="text-xs font-medium text-muted">
          {{ t("dashboard.signingAlgorithm") }}
        </div>
        <div class="mt-1 flex items-center gap-2">
          <span class="text-xl font-semibold">
            {{ systemInfo?.activeSigningAlgorithm ?? "—" }}
          </span>
          <UBadge
            v-if="systemInfo"
            :color="systemInfo.postQuantumSupported ? 'success' : 'neutral'"
            variant="subtle"
            size="sm"
          >
            {{
              systemInfo.postQuantumSupported
                ? t("dashboard.pqcReady")
                : t("dashboard.pqcFallback")
            }}
          </UBadge>
        </div>
      </UCard>

      <UCard>
        <div class="text-xs font-medium text-muted">
          {{ t("dashboard.airGap") }}
        </div>
        <div class="mt-1 text-xl font-semibold">
          {{
            systemInfo
              ? systemInfo.airGap
                ? t("dashboard.enabled")
                : t("dashboard.disabled")
              : "—"
          }}
        </div>
      </UCard>
    </div>

    <UCard>
      <template #header>
        <div>
          <h2 class="text-base font-semibold">
            {{ t("dashboard.downloadsChartTitle") }}
          </h2>
          <p class="text-xs text-muted">
            {{ t("dashboard.downloadsChartSubtitle") }}
          </p>
        </div>
      </template>

      <DownloadsChart :data="sampleDownloads"/>
    </UCard>
  </div>
</template>
