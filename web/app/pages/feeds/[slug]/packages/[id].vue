<script setup lang="ts">
import type { BreadcrumbItem, TableColumn } from "@nuxt/ui";
import {
  apiClient,
  copyToClipboard,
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
type FeedSummary = components["schemas"]["FeedSummaryDto"];
type LinkHealthCheckItem =
  components["schemas"]["LinkHealthCheckItemResultDto"];

const route = useRoute();
const router = useRouter();
const { t, locale } = useI18n();
const auth = useAuthStore();
const toast = useToast();

function safeDecodeURIComponent(raw: string): string {
  try {
    return decodeURIComponent(raw);
  } catch {
    return raw;
  }
}

const feedSlug = computed(() => String(route.params.slug ?? ""));
const packageId = computed(() =>
  safeDecodeURIComponent(String(route.params.id ?? "")),
);

const feed = ref<FeedSummary | null>(null);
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

const promoteOpen = ref(false);
const promoteTargetSlug = ref("");
const promoteComment = ref("");
const promoteError = ref<string | null>(null);
const availableTargetFeeds = ref<FeedSummary[]>([]);

const compareVersion = ref("");
const compareManifestText = ref("");
const loadingCompare = ref(false);

const checkingLinks = ref(false);
const verifyLinkHash = ref(false);
const linkHealthResults = ref<Record<string, LinkHealthCheckItem>>({});
const linkHealthNotice = ref<{
  color: "success" | "warning" | "error";
  text: string;
} | null>(null);

let pkgReqId = 0;
let verReqId = 0;
let compareReqId = 0;
let permReqId = 0;
let copyTimer: ReturnType<typeof setTimeout> | null = null;

onBeforeUnmount(() => {
  if (copyTimer) clearTimeout(copyTimer);
});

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
  { accessorKey: "authenticode", header: t("packages.authenticode") },
  {
    accessorKey: "sizeBytes",
    header: t("packages.size"),
    meta: { class: { th: "text-right", td: "text-right" } },
  },
  { accessorKey: "switches", header: t("packages.switches") },
  { accessorKey: "installerSha256", header: t("packages.sha256") },
  { id: "linkHealth", header: t("linkHealth.colStatus") },
]);

const compareVersionItems = computed(() => {
  const others = (detail.value?.versions ?? []).filter(
    (v) => v.version !== selectedVersion.value,
  );
  return [
    { label: t("packages.noCompare"), value: "__none__" },
    ...others.map((v) => ({ label: `v${v.version}`, value: v.version })),
  ];
});

const promoteFeedItems = computed(() =>
  availableTargetFeeds.value
    .filter((f) => f.feedType !== "Virtual" && f.slug !== feedSlug.value)
    .map((f) => ({
      label: `${f.displayName} (${f.slug})`,
      value: f.slug,
    })),
);

const downloadsSummaryLabel = computed(() => {
  const count = Number(detail.value?.totalDownloads ?? 0);
  const formatted = formatNumber(count, locale.value);
  const rule = new Intl.PluralRules(locale.value).select(count);
  if (rule === "one") {
    return t("packages.downloadsOne", { count: formatted });
  }
  if (rule === "few") {
    return t("packages.downloadsFew", { count: formatted });
  }
  return t("packages.downloadsMany", { count: formatted });
});

function statusTone(status: VersionDetail["status"] | null | undefined) {
  if (status === "Published") return "success";
  if (status === "Quarantined") return "error";
  if (status === "PendingApproval") return "warning";
  return "neutral";
}

const isVirtualFeed = computed(() => feed.value?.feedType === "Virtual");
// Promotion checks feed.read on the source feed and package.promote on the target feed,
// so any authenticated user who can view the source package may open the promote modal.
const canPromote = computed(() => auth.isAuthenticated);
const canApprove = computed(() =>
  feed.value?.requireFourEyesApproval
    ? packagePermissions.value.includes("package.approve")
    : packagePermissions.value.includes("package.approve") ||
      packagePermissions.value.includes("package.publish"),
);
const isSelfApprovalBlocked = computed(() =>
  Boolean(
    feed.value?.requireFourEyesApproval &&
    versionDetail.value?.createdByUserId &&
    auth.session?.userId &&
    versionDetail.value.createdByUserId === auth.session.userId,
  ),
);
const canQuarantine = computed(() =>
  packagePermissions.value.includes("package.quarantine"),
);
const canDeletePackage = computed(() =>
  packagePermissions.value.includes("package.delete"),
);
const canPinVersion = computed(
  () =>
    packagePermissions.value.includes("package.publish") ||
    packagePermissions.value.includes("feed.manage"),
);
const canManageOverlay = computed(() =>
  packagePermissions.value.includes("mirror.overlay.manage"),
);
const canCheckLinks = computed(
  () =>
    packagePermissions.value.includes("package.quarantine") ||
    packagePermissions.value.includes("feed.manage"),
);
const canReapplyOverlay = computed(() => {
  const status = versionDetail.value?.status;
  if (!status) return false;
  if (status === "Published") {
    return packagePermissions.value.includes("package.publish");
  }
  if (status === "Quarantined") {
    return packagePermissions.value.includes("package.quarantine");
  }
  return true;
});
const hasExternalInstallers = computed(() =>
  Boolean(versionDetail.value?.installers.some((i) => i.externalUrl)),
);

function statusLabel(status: VersionDetail["status"] | null | undefined) {
  if (status === "Published") return t("packages.statusPublished");
  if (status === "PendingApproval") return t("packages.statusPendingApproval");
  if (status === "Quarantined") return t("packages.statusQuarantined");
  if (status === "Draft") return t("packages.statusDraft");
  return "—";
}

async function loadPackagePermissions(feedId: string, pkgId: string) {
  const reqId = ++permReqId;
  const userId = auth.session?.userId;
  if (!auth.isAuthenticated || !userId) {
    packagePermissions.value = [];
    return;
  }
  try {
    const { data } = await apiClient.GET("/api/v1/rbac/effective-permissions", {
      params: { query: { userId, feedId, packageIdentifier: pkgId } },
    });
    if (reqId !== permReqId) return;
    packagePermissions.value = data?.effectivePermissions ?? [];
  } catch {
    if (reqId !== permReqId) return;
    packagePermissions.value = [];
  }
}

onMounted(() => {
  void loadPackage();
});

watch([feedSlug, packageId], () => {
  pkgReqId++;
  verReqId++;
  compareReqId++;
  permReqId++;
  detail.value = null;
  feed.value = null;
  packagePermissions.value = [];
  selectedVersion.value = null;
  versionDetail.value = null;
  compareVersion.value = "__none__";
  compareManifestText.value = "";
  linkHealthResults.value = {};
  linkHealthNotice.value = null;
  void loadPackage();
});

async function loadPackage(preserveLinkHealth = false) {
  const reqId = ++pkgReqId;
  const previousVersion = selectedVersion.value;
  loading.value = true;
  errorMsg.value = null;
  try {
    const [pkgRes, feedRes] = await Promise.all([
      apiClient.GET("/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}", {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
          },
        },
      }),
      apiClient.GET("/api/v1/feeds/{feedSlug}", {
        params: { path: { feedSlug: feedSlug.value } },
      }),
    ]);
    if (reqId !== pkgReqId) return;
    feed.value = feedRes.data ?? null;
    if (pkgRes.error || !pkgRes.data) {
      errorMsg.value = formatApiError(pkgRes.error, t("packages.notFound"));
      return;
    }
    const data = pkgRes.data;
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
      await loadVersion(
        selectedVersion.value,
        preserveLinkHealth && selectedVersion.value === previousVersion,
      );
    }
  } catch (err) {
    if (reqId !== pkgReqId) return;
    errorMsg.value =
      err instanceof Error ? err.message : t("packages.notFound");
  } finally {
    if (reqId === pkgReqId) loading.value = false;
  }
}

async function loadVersion(version: string, preserveLinkHealth = false) {
  const reqId = ++verReqId;
  selectedVersion.value = version;
  compareVersion.value = "__none__";
  compareManifestText.value = "";
  if (!preserveLinkHealth) {
    linkHealthResults.value = {};
    linkHealthNotice.value = null;
  }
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
    if (reqId !== verReqId) return;
    if (error || !data) {
      versionDetail.value = null;
      errorMsg.value = formatApiError(error);
      return;
    }
    versionDetail.value = data;
  } catch (err) {
    if (reqId !== verReqId) return;
    versionDetail.value = null;
    errorMsg.value =
      err instanceof Error ? err.message : t("packages.notFound");
  } finally {
    if (reqId === verReqId) loadingVersion.value = false;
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
  } catch (err) {
    errorMsg.value =
      err instanceof Error ? err.message : t("packages.notFound");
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
  } catch (err) {
    quarantineError.value =
      err instanceof Error ? err.message : t("packages.notFound");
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
  } catch (err) {
    deleteVersionOpen.value = false;
    errorMsg.value =
      err instanceof Error ? err.message : t("packages.notFound");
  } finally {
    mutating.value = false;
  }
}

const promoteTargetCanPromote = ref(true);
let promotePermReqId = 0;

async function checkPromoteTargetPermission(slug: string) {
  const reqId = ++promotePermReqId;
  const userId = auth.session?.userId;
  const target = availableTargetFeeds.value.find((f) => f.slug === slug);
  if (!slug || !target || !auth.isAuthenticated || !userId) {
    promoteTargetCanPromote.value = false;
    return;
  }
  try {
    const { data } = await apiClient.GET("/api/v1/rbac/effective-permissions", {
      params: { query: { userId, feedId: target.id } },
    });
    if (reqId !== promotePermReqId) return;
    promoteTargetCanPromote.value =
      data?.effectivePermissions?.includes("package.promote") ?? false;
  } catch {
    if (reqId !== promotePermReqId) return;
    promoteTargetCanPromote.value = true;
  }
}

watch(promoteTargetSlug, (slug) => {
  if (slug && promoteOpen.value) {
    void checkPromoteTargetPermission(slug);
  }
});

async function openPromoteModal() {
  promoteError.value = null;
  promoteComment.value = "";
  promoteTargetCanPromote.value = true;
  promoteOpen.value = true;
  try {
    const { data, error } = await apiClient.GET("/api/v1/feeds");
    if (error) {
      promoteError.value = formatApiError(error, t("feeds.loadFailed"));
      return;
    }
    availableTargetFeeds.value = data ?? [];
    const first = promoteFeedItems.value[0]?.value ?? "";
    promoteTargetSlug.value = first;
    if (first) {
      void checkPromoteTargetPermission(first);
    }
  } catch (err) {
    promoteError.value =
      err instanceof Error ? err.message : t("feeds.loadFailed");
  }
}

async function handlePromote() {
  if (!selectedVersion.value || !promoteTargetSlug.value) return;
  mutating.value = true;
  promoteError.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}/promote",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
            version: selectedVersion.value,
          },
        },
        body: {
          targetFeedSlug: promoteTargetSlug.value,
          comment: promoteComment.value.trim() || null,
        },
      },
    );
    if (error || !data) {
      promoteError.value = formatApiError(error);
      return;
    }
    promoteOpen.value = false;
    toast.add({
      title: t("packages.promotedToast", {
        feed: promoteTargetSlug.value,
        status: statusLabel(data.status),
      }),
      icon: "i-lucide-arrow-up-right",
      color: "success",
    });
  } catch (err) {
    promoteError.value =
      err instanceof Error ? err.message : t("packages.notFound");
  } finally {
    mutating.value = false;
  }
}

async function togglePin() {
  if (!versionDetail.value || !selectedVersion.value) return;
  mutating.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}/pin",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
            version: selectedVersion.value,
          },
        },
        body: { isPinned: !versionDetail.value.isPinned },
      },
    );
    if (error || !data) {
      errorMsg.value = formatApiError(error);
      return;
    }
    versionDetail.value = data;
    await loadPackage();
  } catch (err) {
    errorMsg.value =
      err instanceof Error ? err.message : t("packages.notFound");
  } finally {
    mutating.value = false;
  }
}

watch(compareVersion, async (ver) => {
  const reqId = ++compareReqId;
  if (!ver || ver === "__none__") {
    compareManifestText.value = "";
    return;
  }
  loadingCompare.value = true;
  try {
    const { data } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
            version: ver,
          },
        },
      },
    );
    if (reqId !== compareReqId) return;
    compareManifestText.value = data
      ? JSON.stringify(data.manifest, null, 2)
      : "";
  } catch {
    if (reqId !== compareReqId) return;
    compareManifestText.value = "";
  } finally {
    if (reqId === compareReqId) loadingCompare.value = false;
  }
});

async function handleCheckLinks() {
  if (!selectedVersion.value) return;
  checkingLinks.value = true;
  linkHealthNotice.value = null;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}/check-links",
      {
        params: {
          path: {
            feedSlug: feedSlug.value,
            packageIdentifier: packageId.value,
            version: selectedVersion.value,
          },
        },
        body: { verifyHash: verifyLinkHash.value },
      },
    );
    if (error || !data) {
      errorMsg.value = formatApiError(error, t("linkHealth.checkFailed"));
      return;
    }
    const map: Record<string, LinkHealthCheckItem> = {};
    for (const item of data.items) {
      map[item.installerId] = item;
    }
    linkHealthResults.value = map;
    const hasDriftOrBroken =
      Number(data.brokenCount) > 0 || Number(data.hashDriftCount) > 0;
    linkHealthNotice.value = {
      color:
        Number(data.hashDriftCount) > 0
          ? "error"
          : Number(data.brokenCount) > 0
            ? "warning"
            : "success",
      text: t("linkHealth.checkSummary", {
        checked: data.checkedCount,
        healthy: data.healthyCount,
        broken: data.brokenCount,
        drift: data.hashDriftCount,
      }),
    };
    if (Number(data.autoQuarantinedCount) > 0) {
      const quarantinedCount = Number(data.autoQuarantinedCount);
      toast.add({
        title: t(
          "linkHealth.autoQuarantinedToast",
          { count: quarantinedCount },
          quarantinedCount,
        ),
        icon: "i-lucide-shield-alert",
        color: "error",
      });
      await loadPackage(true);
    } else if (hasDriftOrBroken) {
      toast.add({
        title: linkHealthNotice.value.text,
        icon: "i-lucide-link-2-off",
        color: linkHealthNotice.value.color,
      });
    }
  } catch (err) {
    errorMsg.value =
      err instanceof Error ? err.message : t("linkHealth.checkFailed");
  } finally {
    checkingLinks.value = false;
  }
}

function linkHealthTone(
  status: LinkHealthCheckItem["currentStatus"] | null | undefined,
) {
  if (status === "Healthy") return "success";
  if (status === "Broken") return "error";
  if (status === "HashDrift") return "warning";
  return "neutral";
}

function linkHealthLabel(
  status: LinkHealthCheckItem["currentStatus"] | null | undefined,
) {
  if (status === "Healthy") return t("linkHealth.statusHealthy");
  if (status === "Broken") return t("linkHealth.statusBroken");
  if (status === "HashDrift") return t("linkHealth.statusHashDrift");
  return t("linkHealth.statusUnknown");
}

async function copyText(text: string, markCmd = false) {
  const ok = await copyToClipboard(text);
  toast.add({
    title: ok
      ? t("common.copiedToClipboard")
      : t("common.clipboardUnavailable"),
    icon: ok ? "i-lucide-check" : "i-lucide-circle-alert",
    color: ok ? "success" : "warning",
  });
  if (ok && markCmd) {
    copiedCmd.value = true;
    if (copyTimer) clearTimeout(copyTimer);
    copyTimer = setTimeout(() => {
      copiedCmd.value = false;
      copyTimer = null;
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

          <template
            v-if="auth.isAuthenticated && versionDetail && !isVirtualFeed"
            #right
          >
            <UButton
              v-if="versionDetail.status === 'Published' && canPromote"
              size="sm"
              variant="soft"
              icon="i-lucide-arrow-up-right"
              :disabled="mutating"
              @click="openPromoteModal"
            >
              {{ t("packages.promote") }}
            </UButton>
            <UButton
              v-if="canPinVersion"
              size="sm"
              variant="ghost"
              color="neutral"
              :icon="
                versionDetail.isPinned ? 'i-lucide-pin-off' : 'i-lucide-pin'
              "
              :loading="mutating"
              :aria-label="
                versionDetail.isPinned ? t('packages.unpin') : t('packages.pin')
              "
              @click="togglePin"
            />
            <UTooltip
              v-if="
                versionDetail.status !== 'Published' &&
                canApprove &&
                (versionDetail.status !== 'Quarantined' || canQuarantine)
              "
              :text="
                isSelfApprovalBlocked
                  ? t('packages.selfApprovalBlockedHint')
                  : undefined
              "
              :disabled="!isSelfApprovalBlocked"
            >
              <span
                class="inline-flex"
                :tabindex="isSelfApprovalBlocked ? 0 : undefined"
              >
                <UButton
                  size="sm"
                  color="success"
                  variant="soft"
                  icon="i-lucide-check"
                  :loading="mutating"
                  :disabled="mutating || isSelfApprovalBlocked"
                  @click="approveVersion"
                >
                  {{ t("packages.approve") }}
                </UButton>
              </span>
            </UTooltip>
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
                class="lg:col-span-3 lg:self-start"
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
                      {{ downloadsSummaryLabel }}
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
                class="lg:col-span-3 lg:self-start"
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
                        class="flex items-center gap-1.5 truncate font-mono text-xs font-medium tabular-nums"
                      >
                        <span class="truncate">{{ ver.version }}</span>
                        <UIcon
                          v-if="ver.isPinned"
                          name="i-lucide-pin"
                          role="img"
                          :aria-label="t('packages.pinnedBadge')"
                          :title="t('packages.pinnedBadge')"
                          class="size-3 shrink-0 text-primary"
                        />
                      </div>
                      <div
                        class="mt-0.5 font-mono text-xs text-muted tabular-nums"
                      >
                        {{ formatShortDate(ver.createdAt, locale) }}
                      </div>
                    </div>
                    <StatusDot
                      :tone="statusTone(ver.status)"
                      :aria-label="statusLabel(ver.status)"
                      :title="statusLabel(ver.status)"
                    />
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
                      <div class="flex flex-wrap items-center gap-3">
                        <template
                          v-if="
                            !isVirtualFeed &&
                            hasExternalInstallers &&
                            canCheckLinks
                          "
                        >
                          <USwitch
                            v-model="verifyLinkHash"
                            size="xs"
                            :label="t('linkHealth.verifyHash')"
                          />
                          <UButton
                            size="xs"
                            variant="soft"
                            color="neutral"
                            icon="i-lucide-activity"
                            :loading="checkingLinks"
                            @click="handleCheckLinks"
                          >
                            {{ t("linkHealth.checkNow") }}
                          </UButton>
                        </template>
                        <span class="font-mono text-xs text-muted tabular-nums">
                          {{ versionDetail.installers.length }}
                        </span>
                      </div>
                    </div>
                  </template>

                  <UAlert
                    v-if="linkHealthNotice"
                    :color="linkHealthNotice.color"
                    variant="subtle"
                    icon="i-lucide-activity"
                    :description="linkHealthNotice.text"
                    class="m-3"
                  />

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

                    <template #authenticode-cell="{ row }">
                      <StatusDot
                        v-if="row.original.authenticode?.isSigned"
                        :tone="
                          row.original.authenticode.isCryptographicallyValid
                            ? 'success'
                            : 'error'
                        "
                        :label="
                          row.original.authenticode.isCryptographicallyValid
                            ? row.original.authenticode.isPostQuantum
                              ? `${t('packages.authSignedValid')} (${t('packages.pqcSuffix')})`
                              : t('packages.authSignedValid')
                            : t('packages.authSignedInvalid')
                        "
                        :title="row.original.authenticode.subject ?? undefined"
                      />
                      <StatusDot
                        v-else
                        tone="neutral"
                        :label="t('packages.authUnsigned')"
                      />
                    </template>

                    <template #sizeBytes-cell="{ row }">
                      <span class="font-mono text-xs text-default tabular-nums">
                        {{
                          row.original.sizeBytes !== null &&
                          row.original.sizeBytes !== undefined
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

                    <template #linkHealth-cell="{ row }">
                      <template v-if="!row.original.externalUrl">
                        <span class="font-mono text-xs text-dimmed">
                          {{ t("linkHealth.hostedBlob") }}
                        </span>
                      </template>
                      <template v-else-if="linkHealthResults[row.original.id]">
                        <StatusDot
                          :tone="
                            linkHealthTone(
                              linkHealthResults[row.original.id]!.currentStatus,
                            )
                          "
                          :label="
                            linkHealthResults[row.original.id]!.hashVerified
                              ? `${linkHealthLabel(linkHealthResults[row.original.id]!.currentStatus)} (${t('linkHealth.sha256VerifiedSuffix')})`
                              : linkHealthLabel(
                                  linkHealthResults[row.original.id]!
                                    .currentStatus,
                                )
                          "
                          :title="
                            linkHealthResults[row.original.id]!.detail ??
                            undefined
                          "
                        />
                      </template>
                      <template v-else>
                        <StatusDot
                          :tone="linkHealthTone(row.original.linkHealthStatus)"
                          :label="
                            linkHealthLabel(row.original.linkHealthStatus)
                          "
                          :title="
                            row.original.lastCheckedAt
                              ? t('linkHealth.lastCheckedTitle', {
                                  date: formatShortDate(
                                    row.original.lastCheckedAt,
                                    locale,
                                  ),
                                })
                              : undefined
                          "
                        />
                      </template>
                    </template>
                  </UTable>
                </UCard>

                <UCard :ui="{ body: 'p-0' }">
                  <template #header>
                    <div
                      class="flex flex-wrap items-center justify-between gap-2"
                    >
                      <h2 class="text-sm font-medium text-highlighted">
                        {{ t("packages.manifestJson") }}
                      </h2>
                      <div class="flex items-center gap-2">
                        <USelect
                          v-if="detail.versions.length > 1"
                          v-model="compareVersion"
                          :items="compareVersionItems"
                          value-key="value"
                          size="xs"
                          class="w-44"
                        />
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
                    </div>
                  </template>
                  <div
                    v-if="compareVersion && compareVersion !== '__none__'"
                    class="p-3"
                  >
                    <USkeleton v-if="loadingCompare" class="h-48 w-full" />
                    <ManifestDiffViewer
                      v-else
                      :left-title="`v${compareVersion}`"
                      :right-title="`v${versionDetail.version}`"
                      :left-text="compareManifestText"
                      :right-text="prettyManifest"
                    />
                  </div>
                  <pre
                    v-else
                    class="max-h-96 overflow-auto bg-muted p-4 font-mono text-xs leading-relaxed text-default"
                    >{{ prettyManifest }}</pre>
                </UCard>

                <PackagesCorporateOverlayEditor
                  v-if="
                    auth.isAuthenticated && !isVirtualFeed && canManageOverlay
                  "
                  :feed-slug="feedSlug"
                  :package-identifier="packageId"
                  :selected-version="selectedVersion"
                  :is-immutable="Boolean(feed?.isImmutable)"
                  :published-at="versionDetail.publishedAt"
                  :can-reapply="canReapplyOverlay"
                  @reapplied="loadPackage"
                />
              </div>
            </div>
          </template>
        </div>

        <!-- Promote Modal -->
        <UModal
          v-model:open="promoteOpen"
          :title="t('packages.promoteTitle')"
          :ui="{ content: 'sm:max-w-md' }"
        >
          <template #body>
            <form
              id="promote-version-form"
              class="space-y-4"
              @submit.prevent="handlePromote"
            >
              <UAlert
                v-if="promoteError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="promoteError"
              />
              <UFormField :label="t('packages.targetFeed')" required>
                <USelect
                  v-model="promoteTargetSlug"
                  :items="promoteFeedItems"
                  value-key="value"
                  :placeholder="t('common.selectOption')"
                  class="w-full"
                />
              </UFormField>
              <UAlert
                v-if="promoteTargetSlug && !promoteTargetCanPromote"
                color="warning"
                variant="subtle"
                icon="i-lucide-lock"
                :description="t('packages.missingPromotePermission')"
              />
              <UFormField :label="t('packages.promoteComment')">
                <UTextarea v-model="promoteComment" :rows="2" class="w-full" />
              </UFormField>
            </form>
          </template>

          <template #footer>
            <UButton
              variant="ghost"
              color="neutral"
              :disabled="mutating"
              @click="promoteOpen = false"
            >
              {{ t("common.cancel") }}
            </UButton>
            <UButton
              type="submit"
              form="promote-version-form"
              :loading="mutating"
              :disabled="!promoteTargetSlug || !promoteTargetCanPromote"
            >
              {{ t("packages.promote") }}
            </UButton>
          </template>
        </UModal>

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
