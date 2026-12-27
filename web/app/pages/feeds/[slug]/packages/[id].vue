<script setup lang="ts">
import type { BreadcrumbItem, TableColumn } from "@nuxt/ui";
import {
  apiClient,
  formatApiError,
  formatBytes,
  formatNumber,
  formatShortDate,
} from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type PackageDetail = components["schemas"]["PackageDetailDto"];
type VersionDetail = components["schemas"]["PackageVersionDetailDto"];
type InstallerDetail = components["schemas"]["InstallerDetailDto"];

const route = useRoute();
const router = useRouter();
const { t, locale } = useI18n();
const auth = useAuthStore();
const toast = useToast();

const feedSlug = computed(() => String(route.params.slug ?? ""));
const packageId = computed(() =>
  decodeURIComponent(String(route.params.id ?? "")),
);

const detail = ref<PackageDetail | null>(null);
const packagePermissions = ref<string[]>([]);
const selectedVersion = ref<string | null>(null);
const versionDetail = ref<VersionDetail | null>(null);
const loading = ref(true);
const loadingVersion = ref(false);
const errorMsg = ref<string | null>(null);
const copiedCmd = ref(false);

const quarantineOpen = ref(false);
const quarantineReason = ref("");
const quarantineError = ref<string | null>(null);
const deleteVersionOpen = ref(false);
const mutating = ref(false);

useHead(() => ({
  title: detail.value?.defaultName ?? packageId.value,
}));

const breadcrumbs = computed<BreadcrumbItem[]>(() => [
  { label: t("feeds.title"), to: "/feeds" },
  { label: feedSlug.value, to: `/feeds/${feedSlug.value}` },
  { label: packageId.value },
]);

const installCommand = computed(() => {
  const versionFlag = selectedVersion.value
    ? ` --version "${selectedVersion.value}"`
    : "";
  return `winget install --id "${packageId.value}"${versionFlag} --exact`;
});

const prettyManifest = computed(() =>
  versionDetail.value
    ? JSON.stringify(versionDetail.value.manifest, null, 2)
    : "",
);

const installerColumns = computed<TableColumn<InstallerDetail>[]>(() => [
  { accessorKey: "architecture", header: t("packages.architecture") },
  { accessorKey: "installerType", header: t("packages.installerType") },
  { accessorKey: "scope", header: t("packages.scope") },
  {
    accessorKey: "sizeBytes",
    header: t("packages.size"),
    meta: { class: { th: "text-right", td: "text-right" } },
  },
  { accessorKey: "switches", header: t("packages.switches") },
  { accessorKey: "installerSha256", header: t("packages.sha256") },
]);

function statusTone(status: VersionDetail["status"] | null | undefined) {
  if (status === "Published") return "success";
  if (status === "Quarantined") return "error";
  if (status === "PendingApproval") return "warning";
  return "neutral";
}

const canApprove = computed(
  () =>
    packagePermissions.value.includes("package.approve") ||
    packagePermissions.value.includes("package.publish"),
);
const canQuarantine = computed(() =>
  packagePermissions.value.includes("package.quarantine"),
);
const canDeletePackage = computed(() =>
  packagePermissions.value.includes("package.delete"),
);

function statusLabel(status: VersionDetail["status"] | null | undefined) {
  if (status === "Published") return t("packages.statusPublished");
  if (status === "PendingApproval") return t("packages.statusPendingApproval");
  if (status === "Quarantined") return t("packages.statusQuarantined");
  if (status === "Draft") return t("packages.statusDraft");
  return "—";
}

async function loadPackagePermissions(feedId: string, pkgId: string) {
  const userId = auth.session?.userId;
  if (!auth.isAuthenticated || !userId) {
    packagePermissions.value = [];
    return;
  }
  try {
    const { data } = await apiClient.GET("/api/v1/rbac/effective-permissions", {
      params: { query: { userId, feedId, packageIdentifier: pkgId } },
    });
    packagePermissions.value = data?.effectivePermissions ?? [];
  } catch {
    packagePermissions.value = [];
  }
}

onMounted(() => {
  void loadPackage();
});

watch([feedSlug, packageId], () => {
  selectedVersion.value = null;
  versionDetail.value = null;
  void loadPackage();
});

async function loadPackage() {
  loading.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
          },
        },
      },
    );
    if (error || !data) {
      errorMsg.value = formatApiError(error, t("packages.notFound"));
      return;
    }
    detail.value = data;
    void loadPackagePermissions(data.feedId, data.packageIdentifier);
    const first = data.versions[0]?.version ?? null;
    if (
      first &&
      (!selectedVersion.value ||
        !data.versions.some((v) => v.version === selectedVersion.value))
    ) {
      selectedVersion.value = first;
    }
    if (selectedVersion.value) {
      await loadVersion(selectedVersion.value);
    }
  } finally {
    loading.value = false;
  }
}

async function loadVersion(version: string) {
  selectedVersion.value = version;
  loadingVersion.value = true;
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
            version,
          },
        },
      },
    );
    if (error || !data) {
      errorMsg.value = formatApiError(error);
      return;
    }
    versionDetail.value = data;
  } finally {
    loadingVersion.value = false;
  }
}

async function approveVersion() {
  if (!selectedVersion.value) return;
  mutating.value = true;
  errorMsg.value = null;
  try {
    const { error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}/status",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
            version: selectedVersion.value,
          },
        },
        body: { targetStatus: "Published", comment: null },
      },
    );
    if (error) {
      errorMsg.value = formatApiError(error);
      return;
    }
    toast.add({
      title: t("packages.approvedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadPackage();
  } finally {
    mutating.value = false;
  }
}

function openQuarantineModal() {
  quarantineError.value = null;
  quarantineReason.value = "";
  quarantineOpen.value = true;
}

async function quarantineVersion() {
  if (!selectedVersion.value || !quarantineReason.value.trim()) return;
  mutating.value = true;
  quarantineError.value = null;
  try {
    const { error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}/status",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
            version: selectedVersion.value,
          },
        },
        body: {
          targetStatus: "Quarantined",
          comment: quarantineReason.value.trim(),
        },
      },
    );
    if (error) {
      quarantineError.value = formatApiError(error);
      return;
    }
    quarantineOpen.value = false;
    quarantineReason.value = "";
    toast.add({
      title: t("packages.quarantinedToast"),
      icon: "i-lucide-shield-alert",
      color: "warning",
    });
    await loadPackage();
  } finally {
    mutating.value = false;
  }
}

async function confirmDeleteVersion() {
  if (!selectedVersion.value) return;
  mutating.value = true;
  errorMsg.value = null;
  try {
    const { error } = await apiClient.DELETE(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
            version: selectedVersion.value,
          },
        },
      },
    );
    if (error) {
      errorMsg.value = formatApiError(error);
      deleteVersionOpen.value = false;
      return;
    }
    deleteVersionOpen.value = false;
    selectedVersion.value = null;
    versionDetail.value = null;
    toast.add({
      title: t("packages.versionDeleted"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadPackage();
    if (!detail.value || detail.value.versions.length === 0) {
      await router.push(`/feeds/${feedSlug.value}`);
    }
  } finally {
    mutating.value = false;
  }
}

async function copyText(text: string, markCmd = false) {
  await navigator.clipboard.writeText(text);
  toast.add({
    title: t("common.copiedToClipboard"),
    icon: "i-lucide-check",
    color: "success",
  });
  if (markCmd) {
    copiedCmd.value = true;
    setTimeout(() => {
      copiedCmd.value = false;
    }, 1500);
  }
}
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="package-detail">
      <template #header>
        <UDashboardNavbar>
          <template #leading>
            <UDashboardSidebarCollapse />
            <UBreadcrumb :items="breadcrumbs" />
          </template>

          <template v-if="auth.isAuthenticated && versionDetail" #right>
            <UButton
              v-if="
                versionDetail.status !== 'Published' &&
                canApprove &&
                (versionDetail.status !== 'Quarantined' || canQuarantine)
              "
              size="sm"
              color="success"
              variant="soft"
              icon="i-lucide-check"
              :loading="mutating"
              @click="approveVersion"
            >
              {{ t("packages.approve") }}
            </UButton>
            <UButton
              v-if="versionDetail.status !== 'Quarantined' && canQuarantine"
              size="sm"
              color="warning"
              variant="soft"
              icon="i-lucide-shield-alert"
              :loading="mutating"
              @click="openQuarantineModal"
            >
              {{ t("packages.quarantine") }}
            </UButton>
            <UButton
              v-if="canDeletePackage"
              size="sm"
              color="error"
              variant="ghost"
              icon="i-lucide-trash-2"
              :loading="mutating"
              :aria-label="t('packages.deleteVersion')"
              @click="deleteVersionOpen = true"
            />
          </template>
        </UDashboardNavbar>
      </template>

      <template #body>
        <div class="mx-auto w-full max-w-7xl space-y-6">
          <UAlert
            v-if="errorMsg"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="errorMsg"
          />

          <div v-if="loading" class="space-y-6" aria-busy="true">
            <div class="space-y-4">
              <div class="space-y-2">
                <USkeleton class="h-7 w-56" />
                <USkeleton class="h-3.5 w-80" />
                <USkeleton class="h-4 w-96 max-w-full" />
              </div>

              <div
                class="flex items-center justify-between gap-3 rounded-xl border border-default bg-elevated px-4 py-3"
              >
                <USkeleton class="h-4 w-72 max-w-full" />
                <USkeleton class="h-7 w-16" />
              </div>
            </div>

            <div class="grid gap-6 lg:grid-cols-12">
              <UCard
                :title="t('packages.versions')"
                class="lg:col-span-3"
                :ui="{ body: 'p-3' }"
              >
                <div class="space-y-2">
                  <div
                    v-for="i in 4"
                    :key="i"
                    class="flex items-center justify-between gap-2 rounded-lg px-2 py-2"
                  >
                    <div class="space-y-1.5">
                      <USkeleton class="h-3.5 w-20" />
                      <USkeleton class="h-3 w-16" />
                    </div>
                    <USkeleton class="size-2.5 rounded-full" />
                  </div>
                </div>
              </UCard>

              <div class="space-y-6 lg:col-span-9">
                <UCard :ui="{ body: 'p-0' }">
                  <template #header>
                    <div class="flex items-center justify-between gap-2">
                      <USkeleton class="h-4 w-40" />
                      <USkeleton class="h-3.5 w-8" />
                    </div>
                  </template>
                  <TableSkeleton
                    :rows="2"
                    :columns="5"
                    :two-line-first="false"
                  />
                </UCard>

                <UCard :title="t('packages.manifestJson')">
                  <div class="space-y-2">
                    <USkeleton class="h-3.5 w-1/3" />
                    <USkeleton class="h-3.5 w-2/3" />
                    <USkeleton class="h-3.5 w-1/2" />
                    <USkeleton class="h-3.5 w-3/4" />
                    <USkeleton class="h-3.5 w-2/5" />
                    <USkeleton class="h-3.5 w-3/5" />
                  </div>
                </UCard>
              </div>
            </div>
          </div>

          <template v-else-if="detail">
            <!-- Package Title + Metadata + Signature Command Bar -->
            <div class="space-y-4">
              <div class="flex flex-wrap items-start justify-between gap-4">
                <div class="space-y-1">
                  <h1 class="text-2xl font-medium text-highlighted">
                    {{ detail.defaultName }}
                  </h1>
                  <div
                    class="flex flex-wrap items-center gap-x-3 gap-y-1 font-mono text-xs text-muted"
                  >
                    <span>{{ packageId }}</span>
                    <span class="text-dimmed">·</span>
                    <span>{{ detail.defaultPublisher }}</span>
                    <template v-if="detail.license">
                      <span class="text-dimmed">·</span>
                      <span>{{ detail.license }}</span>
                    </template>
                    <span class="text-dimmed">·</span>
                    <span class="tabular-nums">
                      {{ formatNumber(detail.totalDownloads, locale) }}
                      {{ t("packages.downloads").toLowerCase() }}
                    </span>
                  </div>
                  <p
                    v-if="detail.shortDescription"
                    class="max-w-2xl pt-1 text-sm text-muted"
                  >
                    {{ detail.shortDescription }}
                  </p>
                </div>
              </div>

              <div
                class="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-default bg-elevated px-4 py-3"
              >
                <div class="flex min-w-0 items-center gap-2.5">
                  <span class="font-mono text-xs text-dimmed">$</span>
                  <code class="truncate font-mono text-xs text-highlighted">
                    {{ installCommand }}
                  </code>
                </div>
                <UButton
                  size="xs"
                  variant="soft"
                  color="neutral"
                  :icon="copiedCmd ? 'i-lucide-check' : 'i-lucide-copy'"
                  @click="copyText(installCommand, true)"
                >
                  {{ copiedCmd ? t("common.copied") : t("common.copy") }}
                </UButton>
              </div>
            </div>

            <div class="grid gap-6 lg:grid-cols-12">
              <!-- Versions Sidebar List -->
              <UCard
                :title="t('packages.versions')"
                class="lg:col-span-3"
                :ui="{ body: 'p-2' }"
              >
                <div class="space-y-1">
                  <button
                    v-for="ver in detail.versions"
                    :key="ver.id"
                    type="button"
                    class="flex w-full items-center justify-between gap-2 rounded-lg px-3 py-2.5 text-left transition-colors duration-150"
                    :class="
                      selectedVersion === ver.version
                        ? 'bg-accented text-highlighted ring-1 ring-inset ring-primary/40'
                        : 'text-default hover:bg-muted'
                    "
                    @click="loadVersion(ver.version)"
                  >
                    <div class="min-w-0">
                      <div
                        class="truncate font-mono text-xs font-medium tabular-nums"
                      >
                        {{ ver.version }}
                      </div>
                      <div
                        class="mt-0.5 font-mono text-xs text-muted tabular-nums"
                      >
                        {{ formatShortDate(ver.createdAt, locale) }}
                      </div>
                    </div>
                    <StatusDot :tone="statusTone(ver.status)" />
                  </button>
                </div>
              </UCard>

              <!-- Selected Version Details -->
              <div
                v-if="loadingVersion"
                class="space-y-6 lg:col-span-9"
                aria-busy="true"
              >
                <UCard :ui="{ body: 'p-0' }">
                  <template #header>
                    <div class="flex items-center justify-between gap-2">
                      <USkeleton class="h-4 w-40" />
                      <USkeleton class="h-3.5 w-8" />
                    </div>
                  </template>
                  <TableSkeleton
                    :rows="2"
                    :columns="5"
                    :two-line-first="false"
                  />
                </UCard>

                <UCard :title="t('packages.manifestJson')">
                  <div class="space-y-2">
                    <USkeleton class="h-3.5 w-1/3" />
                    <USkeleton class="h-3.5 w-2/3" />
                    <USkeleton class="h-3.5 w-1/2" />
                    <USkeleton class="h-3.5 w-3/4" />
                    <USkeleton class="h-3.5 w-2/5" />
                  </div>
                </UCard>
              </div>

              <div v-else-if="versionDetail" class="space-y-6 lg:col-span-9">
                <UAlert
                  v-if="versionDetail.status === 'Quarantined'"
                  color="error"
                  variant="subtle"
                  icon="i-lucide-shield-alert"
                  :description="`${t('packages.quarantinedBanner')} ${versionDetail.quarantineReason ?? ''}`"
                />

                <UCard :ui="{ body: 'p-0' }">
                  <template #header>
                    <div
                      class="flex flex-wrap items-center justify-between gap-2"
                    >
                      <div class="flex items-center gap-3">
                        <h2 class="text-sm font-medium text-highlighted">
                          <span class="font-mono tabular-nums">
                            v{{ versionDetail.version }}
                          </span>
                          <span class="mx-1.5 text-dimmed">·</span>
                          {{ t("packages.installers") }}
                        </h2>
                        <StatusDot
                          :tone="statusTone(versionDetail.status)"
                          :label="statusLabel(versionDetail.status)"
                        />
                      </div>
                      <span class="font-mono text-xs text-muted tabular-nums">
                        {{ versionDetail.installers.length }}
                      </span>
                    </div>
                  </template>

                  <UTable
                    :data="versionDetail.installers"
                    :columns="installerColumns"
                  >
                    <template #architecture-cell="{ row }">
                      <span
                        class="font-mono text-xs font-medium text-highlighted"
                      >
                        {{ row.original.architecture }}
                      </span>
                    </template>

                    <template #installerType-cell="{ row }">
                      <span class="font-mono text-xs text-default">
                        {{ row.original.installerType }}
                        <span
                          v-if="row.original.nestedInstallerType"
                          class="text-muted"
                        >
                          ({{ row.original.nestedInstallerType }})
                        </span>
                      </span>
                    </template>

                    <template #scope-cell="{ row }">
                      <span class="font-mono text-xs text-muted">
                        {{ row.original.scope ?? "—" }}
                      </span>
                    </template>

                    <template #sizeBytes-cell="{ row }">
                      <span class="font-mono text-xs text-default tabular-nums">
                        {{
                          row.original.sizeBytes
                            ? formatBytes(row.original.sizeBytes)
                            : t("common.external")
                        }}
                      </span>
                    </template>

                    <template #switches-cell="{ row }">
                      <span class="font-mono text-xs text-muted">
                        {{ row.original.switches?.silent ?? "—" }}
                      </span>
                    </template>

                    <template #installerSha256-cell="{ row }">
                      <div class="inline-flex items-center gap-1">
                        <span class="font-mono text-xs text-muted">
                          {{ row.original.installerSha256.slice(0, 12) }}…
                        </span>
                        <UButton
                          size="xs"
                          variant="ghost"
                          color="neutral"
                          icon="i-lucide-copy"
                          :aria-label="t('common.copy')"
                          @click="copyText(row.original.installerSha256)"
                        />
                      </div>
                    </template>
                  </UTable>
                </UCard>

                <UCard :ui="{ body: 'p-0' }">
                  <template #header>
                    <div class="flex items-center justify-between gap-2">
                      <h2 class="text-sm font-medium text-highlighted">
                        {{ t("packages.manifestJson") }}
                      </h2>
                      <UButton
                        size="xs"
                        variant="ghost"
                        color="neutral"
                        icon="i-lucide-copy"
                        @click="copyText(prettyManifest)"
                      >
                        {{ t("common.copy") }}
                      </UButton>
                    </div>
                  </template>
                  <pre
                    class="max-h-96 overflow-auto bg-muted p-4 font-mono text-xs leading-relaxed text-default"
                    >{{ prettyManifest }}</pre>
                </UCard>
              </div>
            </div>
          </template>
        </div>

        <!-- Quarantine Modal -->
        <UModal
          v-model:open="quarantineOpen"
          :title="t('packages.quarantine')"
          :ui="{ content: 'sm:max-w-md' }"
        >
          <template #body>
            <form
              id="quarantine-form"
              class="space-y-4"
              @submit.prevent="quarantineVersion"
            >
              <UAlert
                v-if="quarantineError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="quarantineError"
              />
              <UFormField :label="t('packages.quarantineReason')" required>
                <UTextarea
                  v-model="quarantineReason"
                  :rows="3"
                  required
                  autofocus
                  class="w-full"
                />
              </UFormField>
            </form>
          </template>

          <template #footer>
            <UButton
              variant="ghost"
              color="neutral"
              :disabled="mutating"
              @click="quarantineOpen = false"
            >
              {{ t("common.cancel") }}
            </UButton>
            <UButton
              type="submit"
              form="quarantine-form"
              color="warning"
              :loading="mutating"
            >
              {{ t("packages.quarantine") }}
            </UButton>
          </template>
        </UModal>

        <!-- Delete Version Confirm -->
        <ConfirmModal
          v-model:open="deleteVersionOpen"
          :title="t('packages.deleteVersionTitle')"
          :description="
            t('packages.deleteVersionDesc', {
              version: selectedVersion ?? '',
              id: packageId,
            })
          "
          :confirm-label="t('packages.deleteVersion')"
          :loading="mutating"
          @confirm="confirmDeleteVersion"
        />
      </template>
    </UDashboardPanel>
  </div>
</template>
