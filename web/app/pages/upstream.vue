<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import {
  apiClient,
  formatApiError,
  formatDateTime,
  formatNumber,
} from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type UpstreamPackageSummary =
  components["schemas"]["UpstreamPackageSummaryDto"];
type UpstreamPackageDetail = components["schemas"]["UpstreamPackageDetailDto"];
type UpstreamSyncStatus = components["schemas"]["UpstreamSyncStatusDto"];
type FeedSummary = components["schemas"]["FeedSummaryDto"];
type PackageVersionStatus = components["schemas"]["PackageVersionStatus"];

const { t, locale } = useI18n();
const auth = useAuthStore();
const toast = useToast();

useHead(() => ({
  title: t("upstream.title"),
}));

const syncStatus = ref<UpstreamSyncStatus | null>(null);
const packages = ref<UpstreamPackageSummary[]>([]);
const totalCount = ref(0);
const page = ref(1);
const pageSize = 25;
const searchQuery = ref("");
const loading = ref(true);
const syncing = ref(false);
const errorMsg = ref<string | null>(null);
const feedsError = ref<string | null>(null);

const feeds = ref<FeedSummary[]>([]);
const importOpen = ref(false);
const selectedPkg = ref<UpstreamPackageDetail | null>(null);
const loadingDetail = ref(false);
const importFeedSlug = ref("");
const importVersion = ref("");
const rehostBinaries = ref(true);
const rehostTouched = ref(false);
const publishImmediately = ref(true);
const importing = ref(false);
const importError = ref<string | null>(null);

let searchReqId = 0;
let detailReqId = 0;

const canSync = computed(() =>
  auth.hasGlobalPermission("system.settings.manage"),
);

const isUpstreamUnavailable = computed(() =>
  Boolean(
    syncStatus.value?.airGapBlocked || syncStatus.value?.enabled === false,
  ),
);

const writableFeeds = computed(() =>
  feeds.value.filter((f) => f.feedType !== "Virtual"),
);

function feedTypeLabel(type: FeedSummary["feedType"]): string {
  if (type === "Mirror") return t("feeds.typeMirror");
  if (type === "Virtual") return t("feeds.typeVirtual");
  return t("feeds.typeHosted");
}

const feedSelectItems = computed(() =>
  writableFeeds.value.map((f) => ({
    label: `${f.displayName} (${f.slug}) — ${feedTypeLabel(f.feedType)}`,
    value: f.slug,
  })),
);

const versionSelectItems = computed(() =>
  (selectedPkg.value?.versions ?? []).map((v) => ({ label: v, value: v })),
);

const importBlockedHint = computed(() => {
  if (isUpstreamUnavailable.value) return t("upstream.airGapImportHint");
  if (writableFeeds.value.length === 0) return t("upstream.noWritableFeeds");
  return undefined;
});

const columns = computed<TableColumn<UpstreamPackageSummary>[]>(() => [
  { accessorKey: "name", header: t("upstream.colPackage") },
  { accessorKey: "latestVersion", header: t("upstream.colLatest") },
  { accessorKey: "tags", header: t("upstream.colTags") },
  {
    id: "actions",
    header: "",
    meta: { class: { th: "text-right", td: "text-right" } },
  },
]);

const rangeLabel = computed(() => {
  if (totalCount.value === 0) return "";
  const from = (page.value - 1) * pageSize + 1;
  const to = Math.min(totalCount.value, page.value * pageSize);
  return t("feeds.showingRange", {
    from: formatNumber(from, locale.value),
    to: formatNumber(to, locale.value),
    total: formatNumber(totalCount.value, locale.value),
  });
});

function statusLabel(status: PackageVersionStatus) {
  if (status === "Published") return t("packages.statusPublished");
  if (status === "PendingApproval") return t("packages.statusPendingApproval");
  if (status === "Quarantined") return t("packages.statusQuarantined");
  return t("packages.statusDraft");
}

const importFeedCanImport = ref(true);
let importPermReqId = 0;

function defaultRehostForFeed(slug: string): boolean {
  const feed = feeds.value.find((f) => f.slug === slug);
  return feed?.feedType === "Mirror";
}

async function checkImportFeedPermission(slug: string) {
  const reqId = ++importPermReqId;
  const userId = auth.session?.userId;
  const feed = feeds.value.find((f) => f.slug === slug);
  if (!slug || !feed || !auth.isAuthenticated || !userId) {
    importFeedCanImport.value = false;
    return;
  }
  try {
    const { data } = await apiClient.GET("/api/v1/rbac/effective-permissions", {
      params: { query: { userId, feedId: feed.id } },
    });
    if (reqId !== importPermReqId) return;
    importFeedCanImport.value =
      data?.effectivePermissions?.includes("mirror.import") ?? false;
  } catch {
    if (reqId !== importPermReqId) return;
    importFeedCanImport.value = true;
  }
}

watch(importFeedSlug, (slug) => {
  if (!rehostTouched.value && slug) {
    rehostBinaries.value = defaultRehostForFeed(slug);
  }
  if (slug) {
    void checkImportFeedPermission(slug);
  } else {
    importFeedCanImport.value = false;
  }
});

onMounted(async () => {
  await auth.fetchSession();
  await Promise.all([loadSearch(), loadFeeds()]);
});

watch(page, () => {
  void loadSearch();
});

async function loadFeeds() {
  feedsError.value = null;
  try {
    const { data, error } = await apiClient.GET("/api/v1/feeds");
    if (error) {
      feedsError.value = formatApiError(error, t("upstream.feedsLoadFailed"));
      return;
    }
    feeds.value = data ?? [];
    if (!importFeedSlug.value) {
      const mirror = feeds.value.find((f) => f.feedType === "Mirror");
      const hosted = feeds.value.find((f) => f.feedType === "Hosted");
      importFeedSlug.value = mirror?.slug ?? hosted?.slug ?? "";
    }
  } catch (err) {
    feedsError.value =
      err instanceof Error ? err.message : t("upstream.feedsLoadFailed");
  }
}

async function loadSearch() {
  const reqId = ++searchReqId;
  loading.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.GET("/api/v1/upstream/search", {
      params: {
        query: {
          q: searchQuery.value.trim() || undefined,
          page: page.value,
          pageSize,
        },
      },
    });
    if (reqId !== searchReqId) return;
    if (error || !data) {
      errorMsg.value = formatApiError(error, t("upstream.loadFailed"));
      return;
    }
    packages.value = data.items;
    totalCount.value = Number(data.totalCount);
    syncStatus.value = data.syncStatus ?? null;
  } catch (err) {
    if (reqId !== searchReqId) return;
    errorMsg.value =
      err instanceof Error ? err.message : t("upstream.loadFailed");
  } finally {
    if (reqId === searchReqId) loading.value = false;
  }
}

function submitSearch() {
  if (page.value !== 1) {
    page.value = 1;
  } else {
    void loadSearch();
  }
}

function clearSearch() {
  searchQuery.value = "";
  submitSearch();
}

async function handleSync(force = false) {
  syncing.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.POST("/api/v1/upstream/sync", {
      params: { query: { force } },
    });
    if (error || !data) {
      errorMsg.value = formatApiError(error, t("upstream.syncFailed"));
      return;
    }
    toast.add({
      title: data.skippedNotModified
        ? t("upstream.syncNotModified")
        : t("upstream.syncSucceeded", {
            count: formatNumber(data.packageCount, locale.value),
          }),
      icon: "i-lucide-refresh-cw",
      color: "success",
    });
    await loadSearch();
  } catch (err) {
    errorMsg.value =
      err instanceof Error ? err.message : t("upstream.syncFailed");
  } finally {
    syncing.value = false;
  }
}

async function openImportModal(pkg: UpstreamPackageSummary) {
  const reqId = ++detailReqId;
  importError.value = null;
  selectedPkg.value = null;
  importVersion.value = pkg.latestVersion ?? "";
  rehostTouched.value = false;
  rehostBinaries.value = importFeedSlug.value
    ? defaultRehostForFeed(importFeedSlug.value)
    : true;
  publishImmediately.value = true;
  importOpen.value = true;
  loadingDetail.value = true;
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/upstream/packages/{packageIdentifier}",
      {
        params: { path: { packageIdentifier: pkg.packageIdentifier } },
      },
    );
    if (reqId !== detailReqId) return;
    if (error || !data) {
      importError.value = formatApiError(error, t("upstream.detailFailed"));
      return;
    }
    selectedPkg.value = data;
    importVersion.value = data.latestVersion ?? data.versions[0] ?? "";
  } catch (err) {
    if (reqId !== detailReqId) return;
    importError.value =
      err instanceof Error ? err.message : t("upstream.detailFailed");
  } finally {
    if (reqId === detailReqId) loadingDetail.value = false;
  }
}

async function handleImport() {
  if (!selectedPkg.value || !importFeedSlug.value || !importVersion.value) {
    return;
  }
  importing.value = true;
  importError.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/mirror/import",
      {
        params: { path: { feedSlug: importFeedSlug.value } },
        body: {
          packageIdentifier: selectedPkg.value.packageIdentifier,
          version: importVersion.value,
          rehostBinaries: rehostBinaries.value,
          publishImmediately: publishImmediately.value,
        },
      },
    );
    if (error || !data) {
      importError.value = formatApiError(error, t("upstream.importFailed"));
      return;
    }
    importOpen.value = false;
    toast.add({
      title: t("upstream.importSucceeded", {
        id: data.version.packageIdentifier,
        version: data.version.version,
        feed: importFeedSlug.value,
      }),
      description: t("upstream.importSummary", {
        rehosted: data.rehostedInstallerCount,
        external: data.externalInstallerCount,
        status: statusLabel(data.version.status),
      }),
      icon: "i-lucide-download",
      color: "success",
    });
  } catch (err) {
    importError.value =
      err instanceof Error ? err.message : t("upstream.importFailed");
  } finally {
    importing.value = false;
  }
}
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="upstream-browser">
      <template #header>
        <UDashboardNavbar :title="t('upstream.title')">
          <template #leading>
            <UDashboardSidebarCollapse />
          </template>

          <template #right>
            <UButton
              v-if="canSync"
              size="sm"
              variant="soft"
              color="neutral"
              icon="i-lucide-refresh-cw"
              :loading="syncing"
              :disabled="isUpstreamUnavailable"
              @click="handleSync(false)"
            >
              {{ t("upstream.syncNow") }}
            </UButton>
          </template>
        </UDashboardNavbar>
      </template>

      <template #body>
        <div class="mx-auto w-full max-w-7xl space-y-6">
          <UAlert
            v-if="syncStatus?.airGapBlocked"
            color="warning"
            variant="subtle"
            icon="i-lucide-shield-off"
            :title="t('upstream.airGapTitle')"
            :description="t('upstream.airGapDesc')"
          />

          <UAlert
            v-else-if="syncStatus && !syncStatus.enabled"
            color="warning"
            variant="subtle"
            icon="i-lucide-pause-circle"
            :title="t('upstream.disabledTitle')"
            :description="t('upstream.disabledDesc')"
          />

          <UAlert
            v-if="errorMsg"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="errorMsg"
          />

          <div
            v-if="syncStatus"
            class="flex flex-wrap items-center gap-x-4 gap-y-1.5 rounded-xl border border-default bg-elevated px-4 py-3 text-xs"
          >
            <StatusDot
              :tone="
                isUpstreamUnavailable
                  ? 'warning'
                  : syncStatus.lastError
                    ? 'error'
                    : syncStatus.lastSucceededAt
                      ? 'success'
                      : 'neutral'
              "
              :label="syncStatus.sourceName"
            />
            <span class="font-mono text-muted tabular-nums">
              {{
                t("upstream.indexedPackages", {
                  count: formatNumber(syncStatus.packageCount, locale),
                })
              }}
            </span>
            <span class="text-dimmed">·</span>
            <span class="font-mono text-muted tabular-nums">
              {{ t("upstream.lastSynced") }}:
              {{ formatDateTime(syncStatus.lastSucceededAt, locale) }}
            </span>
          </div>

          <UAlert
            v-if="syncStatus?.lastError"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="syncStatus.lastError"
          />

          <form
            class="flex flex-wrap items-center justify-between gap-3"
            @submit.prevent="submitSearch"
          >
            <div class="flex flex-1 items-center gap-2 sm:max-w-lg">
              <UInput
                v-model="searchQuery"
                icon="i-lucide-search"
                :placeholder="t('upstream.searchPlaceholder')"
                class="w-full"
              >
                <template v-if="searchQuery" #trailing>
                  <UButton
                    size="xs"
                    variant="ghost"
                    color="neutral"
                    icon="i-lucide-x"
                    :aria-label="t('common.clear')"
                    @click="clearSearch"
                  />
                </template>
              </UInput>
              <UButton type="submit" size="sm" variant="soft" color="neutral">
                {{ t("common.search") }}
              </UButton>
            </div>

            <span
              v-if="rangeLabel"
              class="font-mono text-xs text-muted tabular-nums"
            >
              {{ rangeLabel }}
            </span>
          </form>

          <UCard :ui="{ body: 'p-0' }">
            <TableSkeleton
              v-if="loading && packages.length === 0"
              :rows="6"
              :columns="4"
            />

            <UEmpty
              v-else-if="packages.length === 0"
              variant="naked"
              icon="i-lucide-globe"
              :title="t('upstream.emptyTitle')"
              :description="t('upstream.emptyDesc')"
              class="py-12"
            />

            <UTable
              v-else
              :data="packages"
              :columns="columns"
              :loading="loading"
            >
              <template #name-cell="{ row }">
                <div class="min-w-0">
                  <div class="truncate font-medium text-highlighted">
                    {{ row.original.name }}
                  </div>
                  <div class="truncate font-mono text-xs text-muted">
                    {{ row.original.packageIdentifier }} ·
                    {{ row.original.publisher }}
                  </div>
                </div>
              </template>

              <template #latestVersion-cell="{ row }">
                <span class="font-mono text-xs text-highlighted tabular-nums">
                  {{ row.original.latestVersion ?? "—" }}
                </span>
              </template>

              <template #tags-cell="{ row }">
                <div class="flex max-w-xs flex-wrap gap-1">
                  <UBadge
                    v-for="tag in row.original.tags.slice(0, 4)"
                    :key="tag"
                    size="xs"
                    color="neutral"
                    variant="subtle"
                  >
                    {{ tag }}
                  </UBadge>
                  <span
                    v-if="row.original.tags.length > 4"
                    class="font-mono text-xs text-muted"
                  >
                    +{{ row.original.tags.length - 4 }}
                  </span>
                </div>
              </template>

              <template #actions-cell="{ row }">
                <UTooltip
                  :text="importBlockedHint"
                  :disabled="!importBlockedHint"
                >
                  <span
                    class="inline-flex"
                    :tabindex="importBlockedHint ? 0 : undefined"
                  >
                    <UButton
                      size="xs"
                      variant="soft"
                      icon="i-lucide-download"
                      :disabled="Boolean(importBlockedHint)"
                      @click="openImportModal(row.original)"
                    >
                      {{ t("upstream.importButton") }}
                    </UButton>
                  </span>
                </UTooltip>
              </template>
            </UTable>
          </UCard>

          <div v-if="totalCount > pageSize" class="flex justify-end">
            <UPagination
              v-model:page="page"
              :items-per-page="pageSize"
              :total="totalCount"
              size="sm"
            />
          </div>
        </div>

        <UModal
          v-model:open="importOpen"
          :title="t('upstream.importModalTitle')"
          :ui="{ content: 'sm:max-w-lg' }"
        >
          <template #body>
            <div v-if="loadingDetail" class="space-y-3" aria-busy="true">
              <USkeleton class="h-5 w-2/3" />
              <USkeleton class="h-4 w-1/2" />
              <USkeleton class="h-9 w-full" />
              <USkeleton class="h-9 w-full" />
            </div>

            <form
              v-else-if="selectedPkg"
              id="upstream-import-form"
              class="space-y-4"
              @submit.prevent="handleImport"
            >
              <UAlert
                v-if="importError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="importError"
              />

              <UAlert
                v-if="feedsError"
                color="warning"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="feedsError"
              />

              <div
                class="rounded-lg border border-default bg-muted/40 px-3 py-2.5"
              >
                <div class="font-medium text-highlighted">
                  {{ selectedPkg.name }}
                </div>
                <div class="font-mono text-xs text-muted">
                  {{ selectedPkg.packageIdentifier }} ·
                  {{ selectedPkg.publisher }}
                </div>
              </div>

              <UFormField :label="t('upstream.targetFeed')" required>
                <USelect
                  v-model="importFeedSlug"
                  :items="feedSelectItems"
                  value-key="value"
                  :placeholder="
                    writableFeeds.length === 0
                      ? t('upstream.noWritableFeeds')
                      : t('common.selectOption')
                  "
                  :disabled="writableFeeds.length === 0"
                  class="w-full"
                />
              </UFormField>

              <UAlert
                v-if="importFeedSlug && !importFeedCanImport"
                color="warning"
                variant="subtle"
                icon="i-lucide-lock"
                :description="t('upstream.missingImportPermission')"
              />

              <UFormField :label="t('upstream.version')" required>
                <USelect
                  v-model="importVersion"
                  :items="versionSelectItems"
                  value-key="value"
                  :placeholder="
                    versionSelectItems.length === 0
                      ? t('upstream.noVersionsAvailable')
                      : t('common.selectOption')
                  "
                  :disabled="versionSelectItems.length === 0"
                  class="w-full font-mono"
                />
              </UFormField>

              <div
                class="space-y-3 rounded-lg border border-default bg-muted/40 p-3"
              >
                <USwitch
                  v-model="rehostBinaries"
                  :label="t('upstream.rehostBinaries')"
                  :description="t('upstream.rehostBinariesHint')"
                  @update:model-value="rehostTouched = true"
                />
                <USwitch
                  v-model="publishImmediately"
                  :label="t('publish.publishImmediately')"
                />
              </div>
            </form>

            <UAlert
              v-else-if="importError"
              color="error"
              variant="subtle"
              icon="i-lucide-circle-alert"
              :description="importError"
            />
          </template>

          <template #footer>
            <UButton
              variant="ghost"
              color="neutral"
              :disabled="importing"
              @click="importOpen = false"
            >
              {{ t("common.cancel") }}
            </UButton>
            <UButton
              type="submit"
              form="upstream-import-form"
              icon="i-lucide-download"
              :loading="importing"
              :disabled="
                !selectedPkg ||
                !importFeedSlug ||
                !importVersion ||
                !importFeedCanImport ||
                isUpstreamUnavailable
              "
            >
              {{ t("upstream.importConfirm") }}
            </UButton>
          </template>
        </UModal>
      </template>
    </UDashboardPanel>
  </div>
</template>
