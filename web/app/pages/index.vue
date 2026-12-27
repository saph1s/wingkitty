<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import { apiClient, formatNumber } from "~/api/client";
import type { components } from "~/api/schema";
import type { DownloadPoint } from "~/components/DownloadsChart.vue";
import { useAuthStore } from "~/stores/auth";

type SystemInfo = components["schemas"]["SystemInfoResponse"];
type DashboardSummary = components["schemas"]["DashboardSummaryDto"];
type TopPackageStat = components["schemas"]["TopPackageStat"];

const { t, locale } = useI18n();
const auth = useAuthStore();
const router = useRouter();

useHead(() => ({
  title: t("dashboard.title"),
}));

const systemInfo = ref<SystemInfo | null>(null);
const summary = ref<DashboardSummary | null>(null);
const loading = ref(true);
const apiError = ref(false);

const chartSkeletonBars = [
  "h-12",
  "h-20",
  "h-16",
  "h-28",
  "h-24",
  "h-36",
  "h-32",
  "h-44",
  "h-28",
  "h-40",
  "h-20",
  "h-32",
];

const downloadPoints = computed<DownloadPoint[]>(() => {
  const series = summary.value?.dailyDownloads ?? [];
  return series.map((pt, idx) => ({
    dayIndex: idx,
    day: pt.day,
    label: pt.day.slice(5),
    downloads: Number(pt.downloads ?? 0),
    bytesTransferred: Number(pt.bytesTransferred ?? 0),
  }));
});

const peakDownloads = computed(() =>
  downloadPoints.value.reduce((max, pt) => Math.max(max, pt.downloads), 0),
);

const pendingCount = computed(() =>
  Number(summary.value?.pendingApprovalVersions ?? 0),
);

const wingetApiRange = computed(() => {
  const versions = systemInfo.value?.supportedWinGetApiVersions ?? [];
  if (versions.length === 0) return "—";
  const shorten = (v: string) => {
    const parts = v.split(".");
    return parts.length >= 2 ? `v${parts[0]}.${parts[1]}` : `v${v}`;
  };
  if (versions.length === 1) return shorten(versions[0]!);
  return `${shorten(versions[0]!)} – ${shorten(versions[versions.length - 1]!)}`;
});

const maxTopDownloads = computed(() =>
  (summary.value?.topPackages ?? []).reduce(
    (max, pkg) => Math.max(max, Number(pkg.downloads ?? 0)),
    1,
  ),
);

const topPackageColumns = computed<TableColumn<TopPackageStat>[]>(() => [
  {
    accessorKey: "packageName",
    header: t("dashboard.colPackage"),
  },
  {
    accessorKey: "feedSlug",
    header: t("dashboard.colFeed"),
  },
  {
    accessorKey: "downloads",
    header: t("dashboard.colDownloads"),
    meta: {
      class: {
        th: "text-right",
        td: "text-right",
      },
    },
  },
]);

async function loadOverview() {
  loading.value = true;
  apiError.value = false;
  try {
    const [sysRes, dashRes] = await Promise.all([
      apiClient.GET("/api/v1/system/info"),
      apiClient.GET("/api/v1/dashboard/summary"),
    ]);

    if (sysRes.error || !sysRes.data) {
      apiError.value = true;
    } else {
      systemInfo.value = sysRes.data;
    }

    if (dashRes.error || !dashRes.data) {
      apiError.value = true;
    } else {
      summary.value = dashRes.data;
    }
  } catch {
    apiError.value = true;
  } finally {
    loading.value = false;
  }
}

function openPackage(pkg: TopPackageStat) {
  void router.push(
    `/feeds/${pkg.feedSlug}/packages/${encodeURIComponent(pkg.packageIdentifier)}`,
  );
}

onMounted(() => {
  void loadOverview();
});
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="overview">
      <template #header>
        <UDashboardNavbar :title="t('dashboard.title')">
          <template #leading>
            <UDashboardSidebarCollapse />
          </template>

          <template #right>
            <UButton
              size="sm"
              variant="ghost"
              color="neutral"
              icon="i-lucide-refresh-cw"
              :loading="loading"
              :aria-label="t('common.refresh')"
              @click="loadOverview"
            />
            <UButton
              v-if="auth.isAuthenticated"
              to="/publish"
              size="sm"
              icon="i-lucide-upload"
            >
              {{ t("nav.publish") }}
            </UButton>
            <UButton
              v-else
              to="/feeds"
              size="sm"
              variant="soft"
              color="neutral"
              icon="i-lucide-layers"
            >
              {{ t("nav.feeds") }}
            </UButton>
          </template>
        </UDashboardNavbar>
      </template>

      <template #body>
        <div class="mx-auto w-full max-w-7xl space-y-6">
          <UAlert
            v-if="apiError"
            color="warning"
            variant="subtle"
            icon="i-lucide-triangle-alert"
            :description="t('dashboard.apiUnavailable')"
          />

          <!-- KPI Strip (4 uniform cards, tabular numbers only) -->
          <div class="grid gap-4 sm:grid-cols-2 xl:grid-cols-4">
            <template v-if="loading && !summary">
              <UCard v-for="i in 4" :key="i">
                <div class="space-y-3">
                  <USkeleton class="h-3.5 w-20" />
                  <USkeleton class="h-8 w-24" />
                  <USkeleton class="h-3.5 w-32" />
                </div>
              </UCard>
            </template>

            <template v-else>
              <UCard>
                <div class="text-xs text-muted">
                  {{ t("dashboard.feedsCount") }}
                </div>
                <div
                  class="mt-2 text-3xl font-medium leading-none text-highlighted tabular-nums"
                >
                  {{ summary ? formatNumber(summary.totalFeeds, locale) : "—" }}
                </div>
                <div class="mt-2 text-xs text-muted">
                  {{ t("dashboard.feedsMeta") }}
                </div>
              </UCard>

              <UCard>
                <div class="text-xs text-muted">
                  {{ t("dashboard.packagesCount") }}
                </div>
                <div
                  class="mt-2 text-3xl font-medium leading-none text-highlighted tabular-nums"
                >
                  {{
                    summary ? formatNumber(summary.totalPackages, locale) : "—"
                  }}
                </div>
                <div class="mt-2 text-xs text-muted tabular-nums">
                  {{
                    summary
                      ? t("dashboard.publishedVersionsMeta", {
                          count: formatNumber(
                            summary.publishedVersions,
                            locale,
                          ),
                        })
                      : "—"
                  }}
                </div>
              </UCard>

              <UCard>
                <div class="text-xs text-muted">
                  {{ t("dashboard.downloads30d") }}
                </div>
                <div
                  class="mt-2 text-3xl font-medium leading-none text-highlighted tabular-nums"
                >
                  {{
                    summary
                      ? formatNumber(summary.totalDownloads30d, locale)
                      : "—"
                  }}
                </div>
                <div class="mt-2 text-xs text-muted">
                  {{ t("dashboard.downloadsMeta") }}
                </div>
              </UCard>

              <UCard>
                <div class="text-xs text-muted">
                  {{ t("dashboard.pendingApprovals") }}
                </div>
                <div
                  class="mt-2 text-3xl font-medium leading-none text-highlighted tabular-nums"
                >
                  {{ summary ? formatNumber(pendingCount, locale) : "—" }}
                </div>
                <div class="mt-2">
                  <StatusDot
                    :tone="pendingCount > 0 ? 'warning' : 'success'"
                    :label="
                      pendingCount > 0
                        ? t('dashboard.pendingApprovalsWaiting')
                        : t('dashboard.pendingApprovalsClear')
                    "
                  />
                </div>
              </UCard>
            </template>
          </div>

          <!-- Primary Telemetry Row: 2/3 Main Chart + 1/3 Storage & Runtime Ledger -->
          <div class="grid gap-6 xl:grid-cols-3">
            <UCard class="xl:col-span-2">
              <template #header>
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <div>
                    <h2 class="text-sm font-medium text-highlighted">
                      {{ t("dashboard.downloadsChartTitle") }}
                    </h2>
                    <p class="mt-0.5 text-xs text-muted">
                      {{ t("dashboard.downloadsChartSubtitle") }}
                    </p>
                  </div>
                  <USkeleton v-if="loading && !summary" class="h-3.5 w-24" />
                  <span
                    v-else-if="peakDownloads > 0"
                    class="font-mono text-xs text-muted tabular-nums"
                  >
                    {{
                      t("dashboard.downloadsPeak", {
                        count: formatNumber(peakDownloads, locale),
                      })
                    }}
                  </span>
                </div>
              </template>

              <div
                v-if="loading && !summary"
                class="flex h-64 flex-col justify-between pt-2"
                aria-busy="true"
              >
                <div
                  class="flex flex-1 items-end gap-2 border-b border-default pb-3"
                >
                  <USkeleton
                    v-for="(bar, idx) in chartSkeletonBars"
                    :key="idx"
                    class="flex-1 rounded-t-md rounded-b-none"
                    :class="bar"
                  />
                </div>
                <div class="flex items-center justify-between pt-3">
                  <USkeleton v-for="i in 6" :key="i" class="h-3 w-10" />
                </div>
              </div>
              <DownloadsChart v-else :data="downloadPoints" />
            </UCard>

            <div class="flex flex-col gap-6">
              <UCard :title="t('dashboard.storageTitle')">
                <div
                  v-if="loading && !summary"
                  class="space-y-4"
                  aria-busy="true"
                >
                  <div class="flex items-center justify-between gap-2">
                    <USkeleton class="h-3.5 w-24" />
                    <USkeleton class="h-3.5 w-20" />
                  </div>
                  <USkeleton class="h-2.5 w-full rounded-full" />
                  <div class="space-y-2.5">
                    <div
                      v-for="i in 3"
                      :key="i"
                      class="flex items-center justify-between gap-4"
                    >
                      <USkeleton class="h-3.5 w-24" />
                      <USkeleton class="h-3.5 w-16" />
                    </div>
                  </div>
                </div>
                <StorageBreakdown
                  v-else
                  :physical-bytes="Number(summary?.casPhysicalBytes ?? 0)"
                  :logical-bytes="Number(summary?.casLogicalBytes ?? 0)"
                  :saved-bytes="Number(summary?.dedupSavedBytes ?? 0)"
                  :unique-blobs="Number(summary?.uniqueBlobCount ?? 0)"
                />
              </UCard>

              <UCard :title="t('dashboard.runtimeTitle')">
                <div
                  v-if="loading && !systemInfo"
                  class="space-y-3"
                  aria-busy="true"
                >
                  <div
                    v-for="i in 7"
                    :key="i"
                    class="flex items-center justify-between gap-4"
                  >
                    <USkeleton class="h-3.5 w-28" />
                    <USkeleton class="h-3.5 w-20" />
                  </div>
                </div>
                <dl v-else class="space-y-2.5 text-xs">
                  <div class="flex items-start justify-between gap-4">
                    <dt class="shrink-0 text-muted">
                      {{ t("dashboard.version") }}
                    </dt>
                    <dd
                      class="break-all text-right font-mono text-highlighted tabular-nums"
                    >
                      {{ systemInfo?.version ?? "—" }}
                    </dd>
                  </div>

                  <div class="flex items-center justify-between gap-4">
                    <dt class="text-muted">
                      {{ t("dashboard.wingetApi") }}
                    </dt>
                    <dd
                      class="font-mono text-highlighted tabular-nums"
                      :title="
                        systemInfo?.supportedWinGetApiVersions.join(', ') ??
                        undefined
                      "
                    >
                      {{ wingetApiRange }}
                    </dd>
                  </div>

                  <div class="flex items-center justify-between gap-4">
                    <dt class="text-muted">
                      {{ t("dashboard.storageProvider") }}
                    </dt>
                    <dd class="font-mono text-highlighted">
                      {{ systemInfo?.storageProvider ?? "—" }}
                    </dd>
                  </div>

                  <div class="flex items-center justify-between gap-4">
                    <dt class="text-muted">
                      {{ t("dashboard.deliveryMode") }}
                    </dt>
                    <dd class="font-mono text-highlighted">
                      {{ systemInfo?.deliveryMode ?? "—" }}
                    </dd>
                  </div>

                  <div class="flex items-center justify-between gap-4">
                    <dt class="text-muted">
                      {{ t("dashboard.signingAlgorithm") }}
                    </dt>
                    <dd>
                      <StatusDot
                        v-if="systemInfo"
                        :tone="
                          systemInfo.postQuantumSupported
                            ? 'success'
                            : 'neutral'
                        "
                        mono
                        :label="systemInfo.activeSigningAlgorithm"
                      />
                      <span v-else class="font-mono text-muted">—</span>
                    </dd>
                  </div>

                  <div class="flex items-center justify-between gap-4">
                    <dt class="text-muted">{{ t("dashboard.externalKek") }}</dt>
                    <dd class="font-mono text-toned">
                      {{
                        systemInfo
                          ? systemInfo.hasExternalKek
                            ? t("dashboard.kekConfigured")
                            : t("dashboard.kekLocal")
                          : "—"
                      }}
                    </dd>
                  </div>

                  <div class="flex items-center justify-between gap-4">
                    <dt class="text-muted">{{ t("dashboard.airGap") }}</dt>
                    <dd class="font-mono text-toned">
                      {{
                        systemInfo
                          ? systemInfo.airGap
                            ? t("common.enabled")
                            : t("common.disabled")
                          : "—"
                      }}
                    </dd>
                  </div>
                </dl>
              </UCard>
            </div>
          </div>

          <!-- Top Packages Ranked Table -->
          <UCard :title="t('dashboard.topPackagesTitle')" :ui="{ body: 'p-0' }">
            <TableSkeleton v-if="loading && !summary" :rows="4" :columns="3" />

            <UEmpty
              v-else-if="!summary || summary.topPackages.length === 0"
              variant="naked"
              icon="i-lucide-package"
              :title="t('dashboard.topPackagesEmpty')"
              class="py-10"
            />

            <UTable
              v-else
              :data="summary.topPackages"
              :columns="topPackageColumns"
              @select="(_e, row) => openPackage(row.original)"
            >
              <template #packageName-cell="{ row }">
                <NuxtLink
                  :to="`/feeds/${row.original.feedSlug}/packages/${encodeURIComponent(row.original.packageIdentifier)}`"
                  class="block min-w-0"
                >
                  <div class="truncate font-medium text-highlighted">
                    {{ row.original.packageName }}
                  </div>
                  <div class="truncate font-mono text-xs text-muted">
                    {{ row.original.packageIdentifier }}
                  </div>
                </NuxtLink>
              </template>

              <template #feedSlug-cell="{ row }">
                <span class="font-mono text-xs text-muted">
                  {{ row.original.feedSlug }}
                </span>
              </template>

              <template #downloads-cell="{ row }">
                <div class="inline-flex items-center justify-end gap-3">
                  <div
                    class="hidden h-1.5 w-24 overflow-hidden rounded-full bg-accented sm:block"
                  >
                    <div
                      class="h-full rounded-full bg-primary"
                      :style="{
                        width: `${Math.max(4, Math.round((Number(row.original.downloads) / maxTopDownloads) * 100))}%`,
                      }"
                    />
                  </div>
                  <span
                    class="font-mono text-sm font-medium text-highlighted tabular-nums"
                  >
                    {{ formatNumber(row.original.downloads, locale) }}
                  </span>
                </div>
              </template>
            </UTable>
          </UCard>
        </div>
      </template>
    </UDashboardPanel>
  </div>
</template>
