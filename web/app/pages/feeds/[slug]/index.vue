<script setup lang="ts">
import type { BreadcrumbItem, TableColumn } from "@nuxt/ui";
import {
  apiClient,
  copyToClipboard,
  formatApiError,
  formatDateTime,
  formatNumber,
  formatShortDate,
} from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type FeedSummary = components["schemas"]["FeedSummaryDto"];
type VirtualFeedMember = components["schemas"]["VirtualFeedMemberDto"];
type PackageListItem = components["schemas"]["PackageListItemDto"];
type FeedToken = components["schemas"]["FeedTokenDto"];
type FeedAuthMode = components["schemas"]["FeedAuthMode"];
type DeliveryMode = components["schemas"]["DeliveryMode"];
type LinkHealthFeedSummary = components["schemas"]["LinkHealthFeedSummaryDto"];

const route = useRoute();
const router = useRouter();
const { t, locale } = useI18n();
const auth = useAuthStore();
const toast = useToast();

const feedSlug = computed(() => String(route.params.slug ?? ""));
const activeTab = ref("packages");

const feed = ref<FeedSummary | null>(null);
const feedPermissions = ref<string[]>([]);
const linkHealth = ref<LinkHealthFeedSummary | null>(null);
const loadingFeed = ref(true);

let feedReqId = 0;
let packagesReqId = 0;
let permReqId = 0;
let healthReqId = 0;
let tokensReqId = 0;
let membersReqId = 0;
const packages = ref<PackageListItem[]>([]);
const loadingPackages = ref(true);
const totalPackages = ref(0);
const page = ref(1);
const pageSize = 25;
const searchQuery = ref("");

const tokens = ref<FeedToken[]>([]);
const loadingTokens = ref(false);
const tokensLoaded = ref(false);
const tokensError = ref<string | null>(null);
const newlyIssuedRawToken = ref<string | null>(null);
const newlyIssuedTokenId = ref<string | null>(null);

const connectOpen = ref(false);
const connectToken = ref<string | undefined>(undefined);

const issueTokenOpen = ref(false);
const newTokenName = ref("");
const newTokenScopes = ref<string[]>(["feed:read"]);
const issuingToken = ref(false);
const issueTokenError = ref<string | null>(null);

const allFeeds = ref<FeedSummary[]>([]);
const virtualMembers = ref<VirtualFeedMember[]>([]);
const memberSlugs = ref<string[]>([]);
const addMemberSlug = ref("");
const loadingMembers = ref(false);
const savingMembers = ref(false);
const membersError = ref<string | null>(null);
const tokenScopeOptions = ["feed:read", "feed:push", "feed:promote"];

const rotateTarget = ref<FeedToken | null>(null);
const rotateGraceHours = ref(72);
const rotating = ref(false);
const rotateError = ref<string | null>(null);

const revokeTarget = ref<FeedToken | null>(null);
const revoking = ref(false);

const deleteFeedOpen = ref(false);
const deletingFeed = ref(false);

const savingSettings = ref(false);
const errorMsg = ref<string | null>(null);
const savedSettingsSnapshot = ref("");

const settingsForm = reactive({
  displayName: "",
  description: "",
  authMode: "UrlToken" as FeedAuthMode,
  deliveryMode: "Inherit" as DeliveryMode,
  allowAnonymousCatalog: false,
  requireAuthenticode: false,
  requireFourEyesApproval: false,
  isImmutable: false,
  allowedCidrsText: "",
  allowedThumbprintsText: "",
});

const currentSettingsSnapshot = computed(() => JSON.stringify(settingsForm));
const isSettingsDirty = computed(
  () =>
    !loadingFeed.value &&
    savedSettingsSnapshot.value !== "" &&
    currentSettingsSnapshot.value !== savedSettingsSnapshot.value,
);

function captureSettingsSnapshot() {
  savedSettingsSnapshot.value = currentSettingsSnapshot.value;
}

const authModeOptions: FeedAuthMode[] = [
  "UrlToken",
  "HeaderToken",
  "InternalPublic",
  "EntraId",
];
const deliveryModeOptions: DeliveryMode[] = [
  "Inherit",
  "Proxied",
  "DirectPresigned",
  "CdnRedirect",
];

useHead(() => ({
  title: feed.value?.displayName ?? feedSlug.value,
}));

const breadcrumbs = computed<BreadcrumbItem[]>(() => [
  { label: t("feeds.title"), to: "/feeds" },
  { label: feed.value?.displayName ?? feedSlug.value },
]);

const canManageTokens = computed(() =>
  feedPermissions.value.includes("feed.tokens.manage"),
);
const canManageFeed = computed(() =>
  feedPermissions.value.includes("feed.manage"),
);
const canManageWatchers = computed(() =>
  feedPermissions.value.includes("watcher.manage"),
);
const canPublishToFeed = computed(
  () =>
    feedPermissions.value.includes("package.upload") ||
    feedPermissions.value.includes("package.publish"),
);
const canFullFeedPublish = computed(() =>
  feedPermissions.value.includes("package.publish"),
);

const tabs = computed(() => {
  const items = [
    {
      label: t("feeds.packagesTab"),
      value: "packages",
      icon: "i-lucide-package",
    },
  ];
  if (feed.value?.feedType === "Virtual") {
    items.push({
      label: t("feeds.membersTab"),
      value: "members",
      icon: "i-lucide-git-merge",
    });
  }
  if (feed.value?.feedType !== "Virtual" && canManageWatchers.value) {
    items.push({
      label: t("watchers.tab"),
      value: "watchers",
      icon: "i-lucide-radar",
    });
  }
  if (feed.value?.feedType !== "Virtual" && canManageFeed.value) {
    items.push({
      label: t("gitops.tab"),
      value: "gitops",
      icon: "i-lucide-git-branch",
    });
  }
  if (canManageTokens.value) {
    items.push({
      label: t("feeds.tokensTab"),
      value: "tokens",
      icon: "i-lucide-key-round",
    });
  }
  if (canManageFeed.value) {
    items.push({
      label: t("feeds.settingsTab"),
      value: "settings",
      icon: "i-lucide-sliders-horizontal",
    });
  }
  return items;
});

const availableMemberOptions = computed(() =>
  allFeeds.value
    .filter(
      (f) =>
        f.feedType !== "Virtual" &&
        f.slug !== feedSlug.value &&
        !memberSlugs.value.includes(f.slug),
    )
    .map((f) => ({
      label: `${f.displayName} (${f.slug})`,
      value: f.slug,
    })),
);

const packageColumns = computed<TableColumn<PackageListItem>[]>(() => [
  { accessorKey: "defaultName", header: t("feeds.colPackage") },
  { accessorKey: "latestVersion", header: t("feeds.colVersion") },
  { accessorKey: "latestStatus", header: t("feeds.colStatus") },
  {
    accessorKey: "versionCount",
    header: t("feeds.colVersions"),
    meta: { class: { th: "text-right", td: "text-right" } },
  },
  {
    accessorKey: "totalDownloads",
    header: t("feeds.colDownloads"),
    meta: { class: { th: "text-right", td: "text-right" } },
  },
  {
    accessorKey: "updatedAt",
    header: t("feeds.colUpdated"),
    meta: { class: { th: "text-right", td: "text-right" } },
  },
]);

const tokenColumns = computed<TableColumn<FeedToken>[]>(() => [
  { accessorKey: "name", header: t("feeds.tokenName") },
  { accessorKey: "isExpired", header: t("common.status") },
  { accessorKey: "graceUntil", header: t("feeds.tokenGraceUntil") },
  { accessorKey: "lastUsedAt", header: t("feeds.tokenLastUsed") },
  {
    id: "actions",
    header: "",
    meta: { class: { th: "text-right", td: "text-right" } },
  },
]);

const rangeLabel = computed(() => {
  if (totalPackages.value === 0) return "";
  const from = (page.value - 1) * pageSize + 1;
  const to = Math.min(totalPackages.value, page.value * pageSize);
  return t("feeds.showingRange", {
    from: formatNumber(from, locale.value),
    to: formatNumber(to, locale.value),
    total: formatNumber(totalPackages.value, locale.value),
  });
});

function statusTone(status: PackageListItem["latestStatus"]) {
  if (status === "Published") return "success";
  if (status === "Quarantined") return "error";
  if (status === "PendingApproval") return "warning";
  return "neutral";
}

function statusLabel(status: PackageListItem["latestStatus"]) {
  if (status === "Published") return t("packages.statusPublished");
  if (status === "PendingApproval") return t("packages.statusPendingApproval");
  if (status === "Quarantined") return t("packages.statusQuarantined");
  if (status === "Draft") return t("packages.statusDraft");
  return "—";
}

async function loadFeedPermissions(feedId: string) {
  const reqId = ++permReqId;
  const userId = auth.session?.userId;
  if (!auth.isAuthenticated || !userId) {
    feedPermissions.value = [];
    return;
  }
  try {
    const { data } = await apiClient.GET("/api/v1/rbac/effective-permissions", {
      params: { query: { userId, feedId } },
    });
    if (reqId !== permReqId) return;
    feedPermissions.value = data?.effectivePermissions ?? [];
  } catch {
    if (reqId !== permReqId) return;
    feedPermissions.value = [];
  }
}

async function initFeed() {
  activeTab.value = "packages";
  page.value = 1;
  searchQuery.value = "";
  errorMsg.value = null;
  membersError.value = null;
  tokensError.value = null;
  feed.value = null;
  packages.value = [];
  totalPackages.value = 0;
  virtualMembers.value = [];
  memberSlugs.value = [];
  allFeeds.value = [];
  newlyIssuedRawToken.value = null;
  newlyIssuedTokenId.value = null;
  savedSettingsSnapshot.value = "";
  tokens.value = [];
  tokensLoaded.value = false;
  feedPermissions.value = [];
  linkHealth.value = null;
  await Promise.all([loadFeed(), loadPackages()]);
}

async function loadLinkHealth() {
  const reqId = ++healthReqId;
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/link-health",
      {
        params: { path: { feedSlug: feedSlug.value } },
      },
    );
    if (reqId !== healthReqId) return;
    if (!error && data) linkHealth.value = data;
  } catch {
    // Non-blocking: feed catalog remains usable when link health cannot be fetched
  }
}

onMounted(() => {
  void initFeed();
});

watch(feedSlug, () => {
  void initFeed();
});

watch(activeTab, (tab) => {
  if (tab === "tokens") void loadTokens();
  if (tab === "members") void loadVirtualMembers();
});

watch(tabs, (items) => {
  if (!items.some((item) => item.value === activeTab.value)) {
    activeTab.value = "packages";
  }
});

watch(page, () => {
  void loadPackages();
});

function confirmLeaveIfSettingsDirty(): boolean {
  if (!isSettingsDirty.value) return true;
  return window.confirm(t("feeds.unsavedSettingsConfirm"));
}

onBeforeRouteLeave(() => confirmLeaveIfSettingsDirty());
onBeforeRouteUpdate(() => confirmLeaveIfSettingsDirty());

async function loadFeed() {
  const reqId = ++feedReqId;
  loadingFeed.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.GET("/api/v1/feeds/{feedSlug}", {
      params: { path: { feedSlug: feedSlug.value } },
    });
    if (reqId !== feedReqId) return;
    if (error || !data) {
      errorMsg.value = formatApiError(error, t("feeds.loadFailed"));
      return;
    }
    feed.value = data;
    settingsForm.displayName = data.displayName;
    settingsForm.description = data.description ?? "";
    settingsForm.authMode = data.authMode;
    settingsForm.deliveryMode = data.deliveryMode;
    settingsForm.allowAnonymousCatalog = data.allowAnonymousCatalog;
    settingsForm.requireAuthenticode = data.requireAuthenticode;
    settingsForm.requireFourEyesApproval = data.requireFourEyesApproval;
    settingsForm.isImmutable = Boolean(data.isImmutable);
    settingsForm.allowedCidrsText = (data.allowedCidrs ?? []).join("\n");
    settingsForm.allowedThumbprintsText = (
      data.allowedAuthenticodeThumbprints ?? []
    ).join("\n");
    captureSettingsSnapshot();
    void loadFeedPermissions(data.id);
    if (data.feedType !== "Virtual") void loadLinkHealth();
  } catch (err) {
    if (reqId !== feedReqId) return;
    errorMsg.value = err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    if (reqId === feedReqId) loadingFeed.value = false;
  }
}

async function loadPackages() {
  const reqId = ++packagesReqId;
  loadingPackages.value = true;
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/packages",
      {
        params: {
          path: { feedSlug: feedSlug.value },
          query: {
            q: searchQuery.value.trim() || undefined,
            page: page.value,
            pageSize,
          },
        },
      },
    );
    if (reqId !== packagesReqId) return;
    if (error) {
      errorMsg.value = formatApiError(error);
      return;
    }
    packages.value = data?.items ?? [];
    totalPackages.value = Number(data?.totalCount ?? 0);
  } catch (err) {
    if (reqId !== packagesReqId) return;
    errorMsg.value = err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    if (reqId === packagesReqId) loadingPackages.value = false;
  }
}

function submitSearch() {
  if (page.value !== 1) {
    page.value = 1;
  } else {
    void loadPackages();
  }
}

function clearSearch() {
  searchQuery.value = "";
  submitSearch();
}

function openPackage(pkg: PackageListItem) {
  void router.push(
    `/feeds/${feedSlug.value}/packages/${encodeURIComponent(pkg.packageIdentifier)}`,
  );
}

function handlePackageRowSelect(event: Event, pkg: PackageListItem) {
  const target = event.target as HTMLElement | null;
  if (target?.closest("a")) return;
  openPackage(pkg);
}

async function loadTokens() {
  const reqId = ++tokensReqId;
  loadingTokens.value = true;
  tokensError.value = null;
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/tokens",
      {
        params: { path: { feedSlug: feedSlug.value } },
      },
    );
    if (reqId !== tokensReqId) return;
    if (error) {
      tokensError.value = formatApiError(error);
      return;
    }
    tokens.value = data ?? [];
  } catch (err) {
    if (reqId !== tokensReqId) return;
    tokensError.value =
      err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    if (reqId === tokensReqId) {
      tokensLoaded.value = true;
      loadingTokens.value = false;
    }
  }
}

function openIssueTokenModal() {
  issueTokenError.value = null;
  newTokenName.value = "";
  newTokenScopes.value = ["feed:read"];
  issueTokenOpen.value = true;
}

function toggleTokenScope(scope: string) {
  const idx = newTokenScopes.value.indexOf(scope);
  if (idx >= 0) {
    if (newTokenScopes.value.length > 1) newTokenScopes.value.splice(idx, 1);
  } else {
    newTokenScopes.value.push(scope);
  }
}

async function handleIssueToken() {
  issuingToken.value = true;
  issueTokenError.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/tokens",
      {
        params: { path: { feedSlug: feedSlug.value } },
        body: {
          name: newTokenName.value.trim(),
          scopes: [...newTokenScopes.value],
        },
      },
    );
    if (error || !data) {
      issueTokenError.value = formatApiError(error);
      return;
    }
    newlyIssuedRawToken.value = data.rawToken;
    newlyIssuedTokenId.value = data.token.id;
    newTokenName.value = "";
    issueTokenOpen.value = false;
    toast.add({
      title: t("feeds.tokenIssued"),
      icon: "i-lucide-key-round",
      color: "success",
    });
    await loadTokens();
  } catch (err) {
    issueTokenError.value =
      err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    issuingToken.value = false;
  }
}

function openRotateModal(tok: FeedToken) {
  rotateError.value = null;
  rotateGraceHours.value = 72;
  rotateTarget.value = tok;
}

async function handleRotateToken() {
  if (!rotateTarget.value) return;
  if (
    !Number.isInteger(rotateGraceHours.value) ||
    rotateGraceHours.value < 0 ||
    rotateGraceHours.value > 2160
  ) {
    rotateError.value = t("feeds.graceHoursInvalid");
    return;
  }
  rotating.value = true;
  rotateError.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/tokens/{tokenId}/rotate",
      {
        params: {
          path: { feedSlug: feedSlug.value, tokenId: rotateTarget.value.id },
        },
        body: { graceHours: rotateGraceHours.value },
      },
    );
    if (error || !data) {
      rotateError.value = formatApiError(error);
      return;
    }
    newlyIssuedRawToken.value = data.rawToken;
    newlyIssuedTokenId.value = data.newToken.id;
    rotateTarget.value = null;
    toast.add({
      title: t("feeds.tokenRotated"),
      icon: "i-lucide-refresh-cw",
      color: "success",
    });
    await loadTokens();
  } catch (err) {
    rotateError.value =
      err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    rotating.value = false;
  }
}

async function confirmRevokeToken() {
  if (!revokeTarget.value) return;
  const revokedId = revokeTarget.value.id;
  revoking.value = true;
  try {
    const { error } = await apiClient.DELETE(
      "/api/v1/feeds/{feedSlug}/tokens/{tokenId}",
      {
        params: {
          path: { feedSlug: feedSlug.value, tokenId: revokedId },
        },
      },
    );
    if (error) {
      tokensError.value = formatApiError(error);
      revokeTarget.value = null;
      return;
    }
    if (newlyIssuedTokenId.value === revokedId) {
      newlyIssuedRawToken.value = null;
      newlyIssuedTokenId.value = null;
    }
    revokeTarget.value = null;
    toast.add({
      title: t("feeds.tokenRevoked"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadTokens();
  } catch (err) {
    revokeTarget.value = null;
    tokensError.value =
      err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    revoking.value = false;
  }
}

async function loadVirtualMembers() {
  const reqId = ++membersReqId;
  loadingMembers.value = true;
  membersError.value = null;
  try {
    const [membersRes, feedsRes] = await Promise.all([
      apiClient.GET("/api/v1/feeds/{feedSlug}/members", {
        params: { path: { feedSlug: feedSlug.value } },
      }),
      apiClient.GET("/api/v1/feeds"),
    ]);
    if (reqId !== membersReqId) return;
    if (membersRes.error) {
      membersError.value = formatApiError(membersRes.error);
      return;
    }
    if (!feedsRes.response.ok || !feedsRes.data) {
      membersError.value = t("feeds.loadFailed");
    }
    virtualMembers.value = membersRes.data ?? [];
    memberSlugs.value = virtualMembers.value.map((m) => m.targetFeedSlug);
    allFeeds.value = feedsRes.data ?? [];
  } catch (err) {
    if (reqId !== membersReqId) return;
    membersError.value =
      err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    if (reqId === membersReqId) loadingMembers.value = false;
  }
}

function addVirtualMember() {
  if (!addMemberSlug.value || memberSlugs.value.includes(addMemberSlug.value)) {
    return;
  }
  memberSlugs.value.push(addMemberSlug.value);
  addMemberSlug.value = "";
}

function moveVirtualMember(index: number, delta: number) {
  const target = index + delta;
  if (target < 0 || target >= memberSlugs.value.length) return;
  const copy = [...memberSlugs.value];
  const [moved] = copy.splice(index, 1);
  copy.splice(target, 0, moved!);
  memberSlugs.value = copy;
}

function removeVirtualMember(slug: string) {
  memberSlugs.value = memberSlugs.value.filter((s) => s !== slug);
}

async function saveVirtualMembers() {
  savingMembers.value = true;
  membersError.value = null;
  try {
    const { data, error } = await apiClient.PUT(
      "/api/v1/feeds/{feedSlug}/members",
      {
        params: { path: { feedSlug: feedSlug.value } },
        body: { targetFeedSlugs: memberSlugs.value },
      },
    );
    if (error || !data) {
      membersError.value = formatApiError(error);
      return;
    }
    virtualMembers.value = data;
    memberSlugs.value = data.map((m) => m.targetFeedSlug);
    toast.add({
      title: t("feeds.membersSaved"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadPackages();
  } catch (err) {
    membersError.value =
      err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    savingMembers.value = false;
  }
}

async function handleSaveSettings() {
  savingSettings.value = true;
  errorMsg.value = null;
  try {
    const cidrs = settingsForm.allowedCidrsText
      .split(/[\n,]/)
      .map((s) => s.trim())
      .filter(Boolean);
    const thumbprints = settingsForm.requireAuthenticode
      ? settingsForm.allowedThumbprintsText
          .split(/[\n,]/)
          .map((s) => s.trim())
          .filter(Boolean)
      : [];

    const { data, error } = await apiClient.PUT("/api/v1/feeds/{feedSlug}", {
      params: { path: { feedSlug: feedSlug.value } },
      body: {
        displayName: settingsForm.displayName.trim(),
        description: settingsForm.description.trim() || null,
        authMode: settingsForm.authMode,
        deliveryMode: settingsForm.deliveryMode,
        allowAnonymousCatalog: settingsForm.allowAnonymousCatalog,
        requireAuthenticode: settingsForm.requireAuthenticode,
        requireFourEyesApproval: settingsForm.requireFourEyesApproval,
        isImmutable: settingsForm.isImmutable,
        allowedCidrs: cidrs,
        allowedAuthenticodeThumbprints: thumbprints,
      },
    });
    if (error || !data) {
      errorMsg.value = formatApiError(error);
      return;
    }
    feed.value = data;
    captureSettingsSnapshot();
    auth.notifyFeedsChanged();
    toast.add({
      title: t("feeds.settingsSaved"),
      icon: "i-lucide-check",
      color: "success",
    });
  } catch (err) {
    errorMsg.value = err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    savingSettings.value = false;
  }
}

async function confirmDeleteFeed() {
  deletingFeed.value = true;
  try {
    const { error } = await apiClient.DELETE("/api/v1/feeds/{feedSlug}", {
      params: { path: { feedSlug: feedSlug.value } },
    });
    if (error) {
      errorMsg.value = formatApiError(error);
      deleteFeedOpen.value = false;
      return;
    }
    deleteFeedOpen.value = false;
    auth.notifyFeedsChanged();
    toast.add({
      title: t("feeds.feedDeleted"),
      icon: "i-lucide-check",
      color: "success",
    });
    await router.push("/feeds");
  } catch (err) {
    deleteFeedOpen.value = false;
    errorMsg.value = err instanceof Error ? err.message : t("feeds.loadFailed");
  } finally {
    deletingFeed.value = false;
  }
}

function openConnectWithToken(raw?: string) {
  connectToken.value = raw;
  connectOpen.value = true;
}

async function copyRawToken() {
  if (!newlyIssuedRawToken.value) return;
  const ok = await copyToClipboard(newlyIssuedRawToken.value);
  toast.add({
    title: ok
      ? t("common.copiedToClipboard")
      : t("common.clipboardUnavailable"),
    icon: ok ? "i-lucide-check" : "i-lucide-circle-alert",
    color: ok ? "success" : "warning",
  });
}
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="feed-detail">
      <template #header>
        <UDashboardNavbar>
          <template #leading>
            <UDashboardSidebarCollapse />
            <UBreadcrumb :items="breadcrumbs" />
          </template>

          <template #right>
            <UButton
              size="sm"
              variant="soft"
              color="neutral"
              icon="i-lucide-terminal"
              @click="openConnectWithToken(newlyIssuedRawToken ?? undefined)"
            >
              {{ t("feeds.connectSource") }}
            </UButton>
            <UButton
              v-if="canPublishToFeed && feed?.feedType !== 'Virtual'"
              size="sm"
              :to="`/publish?feed=${encodeURIComponent(feedSlug)}`"
              icon="i-lucide-upload"
            >
              {{ t("nav.publish") }}
            </UButton>
          </template>
        </UDashboardNavbar>

        <UDashboardToolbar>
          <template #left>
            <UTabs
              v-model="activeTab"
              :items="tabs"
              :content="false"
              variant="link"
              color="primary"
              :ui="{
                root: 'h-full',
                list: 'h-full items-stretch border-b-0 mb-0 gap-1 p-0',
                trigger: 'h-full py-0 px-3 rounded-none',
                indicator: 'bottom-0 h-0.5 rounded-none',
              }"
            />
          </template>

          <template #right>
            <USkeleton
              v-if="loadingFeed && !feed"
              class="hidden h-3.5 w-52 md:block"
            />
            <div
              v-else-if="feed"
              class="hidden shrink-0 items-center gap-3 whitespace-nowrap font-mono text-xs text-muted xl:flex"
            >
              <span>/s/{{ feedSlug }}/api</span>
              <span class="text-dimmed">·</span>
              <span>{{ feed.authMode }}</span>
              <template v-if="feed.feedType !== 'Virtual'">
                <span class="text-dimmed">·</span>
                <span>{{ feed.deliveryMode }}</span>
              </template>
            </div>
          </template>
        </UDashboardToolbar>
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

          <!-- Packages Tab -->
          <Transition name="wk-tab" mode="out-in">
            <div
              v-if="activeTab === 'packages'"
              key="packages"
              class="space-y-4"
            >
              <div
                v-if="
                  linkHealth && Number(linkHealth.externalInstallerCount) > 0
                "
                class="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-default bg-elevated px-4 py-2.5 text-xs"
              >
                <div class="flex flex-wrap items-center gap-x-4 gap-y-1.5">
                  <span class="font-medium text-highlighted">
                    {{ t("linkHealth.summaryTitle") }}
                  </span>
                  <StatusDot
                    tone="success"
                    :label="
                      t('linkHealth.healthyCount', {
                        count: linkHealth.healthyCount,
                      })
                    "
                  />
                  <StatusDot
                    v-if="Number(linkHealth.brokenCount) > 0"
                    tone="error"
                    :label="
                      t('linkHealth.brokenCount', {
                        count: linkHealth.brokenCount,
                      })
                    "
                  />
                  <StatusDot
                    v-if="Number(linkHealth.hashDriftCount) > 0"
                    tone="warning"
                    :label="
                      t('linkHealth.hashDriftCount', {
                        count: linkHealth.hashDriftCount,
                      })
                    "
                  />
                  <StatusDot
                    v-if="Number(linkHealth.unknownCount) > 0"
                    tone="neutral"
                    :label="
                      t('linkHealth.unknownCount', {
                        count: linkHealth.unknownCount,
                      })
                    "
                  />
                </div>
                <span class="font-mono text-muted tabular-nums">
                  {{ t("linkHealth.lastChecked") }}:
                  {{ formatDateTime(linkHealth.lastCheckedAt, locale) }}
                </span>
              </div>

              <form
                class="flex flex-wrap items-center justify-between gap-3"
                @submit.prevent="submitSearch"
              >
                <div class="flex flex-1 items-center gap-2 sm:max-w-md">
                  <UInput
                    v-model="searchQuery"
                    icon="i-lucide-search"
                    :placeholder="t('feeds.searchPlaceholder')"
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
                  <UButton
                    type="submit"
                    size="sm"
                    variant="soft"
                    color="neutral"
                  >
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
                  v-if="loadingPackages && packages.length === 0"
                  :rows="5"
                  :columns="6"
                />

                <UEmpty
                  v-else-if="packages.length === 0"
                  variant="naked"
                  icon="i-lucide-package"
                  :title="t('feeds.emptyPackagesTitle')"
                  :description="t('feeds.emptyPackagesDesc')"
                  :actions="
                    canPublishToFeed && feed?.feedType !== 'Virtual'
                      ? [
                          {
                            label: t('feeds.publishFirst'),
                            icon: 'i-lucide-upload',
                            to: `/publish?feed=${encodeURIComponent(feedSlug)}`,
                          },
                        ]
                      : undefined
                  "
                  class="py-12"
                />

                <UTable
                  v-else
                  :data="packages"
                  :columns="packageColumns"
                  :loading="loadingPackages"
                  @select="
                    (_e, row) => handlePackageRowSelect(_e, row.original)
                  "
                >
                  <template #defaultName-cell="{ row }">
                    <NuxtLink
                      :to="`/feeds/${feedSlug}/packages/${encodeURIComponent(row.original.packageIdentifier)}`"
                      class="block min-w-0"
                    >
                      <div class="truncate font-medium text-highlighted">
                        {{ row.original.defaultName }}
                      </div>
                      <div class="truncate font-mono text-xs text-muted">
                        {{ row.original.packageIdentifier }} ·
                        {{ row.original.defaultPublisher }}
                      </div>
                    </NuxtLink>
                  </template>

                  <template #latestVersion-cell="{ row }">
                    <span
                      class="font-mono text-xs text-highlighted tabular-nums"
                    >
                      {{ row.original.latestVersion ?? "—" }}
                    </span>
                  </template>

                  <template #latestStatus-cell="{ row }">
                    <StatusDot
                      :tone="statusTone(row.original.latestStatus)"
                      :label="statusLabel(row.original.latestStatus)"
                    />
                  </template>

                  <template #versionCount-cell="{ row }">
                    <span class="font-mono text-xs text-muted tabular-nums">
                      {{ formatNumber(row.original.versionCount, locale) }}
                    </span>
                  </template>

                  <template #totalDownloads-cell="{ row }">
                    <span
                      class="font-mono text-xs font-medium text-highlighted tabular-nums"
                    >
                      {{ formatNumber(row.original.totalDownloads, locale) }}
                    </span>
                  </template>

                  <template #updatedAt-cell="{ row }">
                    <span class="font-mono text-xs text-muted tabular-nums">
                      {{ formatShortDate(row.original.updatedAt, locale) }}
                    </span>
                  </template>
                </UTable>
              </UCard>

              <div v-if="totalPackages > pageSize" class="flex justify-end">
                <UPagination
                  v-model:page="page"
                  :items-per-page="pageSize"
                  :total="totalPackages"
                  size="sm"
                />
              </div>
            </div>

            <!-- Virtual Feed Members Tab -->
            <div
              v-else-if="activeTab === 'members'"
              key="members"
              class="max-w-3xl space-y-4"
            >
              <UAlert
                v-if="membersError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="membersError"
              />

              <UCard
                :title="t('feeds.membersTitle')"
                :description="t('feeds.membersDesc')"
              >
                <div v-if="loadingMembers" class="space-y-3" aria-busy="true">
                  <USkeleton v-for="i in 3" :key="i" class="h-12 w-full" />
                </div>

                <div v-else class="space-y-4">
                  <div
                    v-if="canManageFeed"
                    class="flex flex-wrap items-center gap-2"
                  >
                    <USelect
                      v-model="addMemberSlug"
                      :items="availableMemberOptions"
                      value-key="value"
                      :placeholder="t('feeds.selectTargetFeed')"
                      :disabled="availableMemberOptions.length === 0"
                      class="flex-1"
                    />
                    <UButton
                      size="sm"
                      variant="soft"
                      icon="i-lucide-plus"
                      :disabled="!addMemberSlug"
                      @click="addVirtualMember"
                    >
                      {{ t("feeds.addMember") }}
                    </UButton>
                  </div>

                  <UEmpty
                    v-if="memberSlugs.length === 0"
                    variant="naked"
                    icon="i-lucide-git-merge"
                    :title="t('feeds.noMembers')"
                    class="py-8"
                  />

                  <div v-else class="space-y-2">
                    <div
                      v-for="(slug, idx) in memberSlugs"
                      :key="slug"
                      class="flex items-center justify-between gap-3 rounded-lg border border-default bg-muted/40 px-3 py-2.5"
                    >
                      <div class="flex items-center gap-3">
                        <span
                          class="flex size-6 items-center justify-center rounded bg-accented font-mono text-xs font-medium text-primary tabular-nums"
                        >
                          {{ idx + 1 }}
                        </span>
                        <span class="font-mono text-sm text-highlighted">
                          {{ slug }}
                        </span>
                      </div>

                      <div v-if="canManageFeed" class="flex items-center gap-1">
                        <UButton
                          size="xs"
                          variant="ghost"
                          color="neutral"
                          icon="i-lucide-arrow-up"
                          :aria-label="t('feeds.moveMemberUp')"
                          :disabled="idx === 0"
                          @click="moveVirtualMember(idx, -1)"
                        />
                        <UButton
                          size="xs"
                          variant="ghost"
                          color="neutral"
                          icon="i-lucide-arrow-down"
                          :aria-label="t('feeds.moveMemberDown')"
                          :disabled="idx === memberSlugs.length - 1"
                          @click="moveVirtualMember(idx, 1)"
                        />
                        <UButton
                          size="xs"
                          color="error"
                          variant="ghost"
                          icon="i-lucide-x"
                          :aria-label="t('common.delete')"
                          @click="removeVirtualMember(slug)"
                        />
                      </div>
                    </div>
                  </div>

                  <div v-if="canManageFeed" class="flex justify-end pt-2">
                    <UButton
                      :loading="savingMembers"
                      @click="saveVirtualMembers"
                    >
                      {{ t("common.save") }}
                    </UButton>
                  </div>
                </div>
              </UCard>
            </div>

            <!-- Watchers Tab -->
            <FeedsFeedWatchersTab
              v-else-if="activeTab === 'watchers'"
              key="watchers"
              :feed-id="feed?.id ?? null"
              :feed-slug="feedSlug"
              :can-publish="canFullFeedPublish"
            />

            <!-- GitOps Tab -->
            <FeedsFeedGitOpsTab
              v-else-if="activeTab === 'gitops'"
              key="gitops"
              :feed-slug="feedSlug"
              :can-publish="canFullFeedPublish"
            />

            <!-- Tokens Tab -->
            <div
              v-else-if="activeTab === 'tokens'"
              key="tokens"
              class="space-y-4"
            >
              <div class="flex flex-wrap items-center justify-between gap-4">
                <div>
                  <h2 class="text-sm font-medium text-highlighted">
                    {{ t("feeds.tokensTitle") }}
                  </h2>
                  <p class="mt-0.5 text-xs text-muted">
                    {{ t("feeds.tokensSubtitle") }}
                  </p>
                </div>
                <UButton
                  size="sm"
                  icon="i-lucide-plus"
                  @click="openIssueTokenModal"
                >
                  {{ t("feeds.issueToken") }}
                </UButton>
              </div>

              <UAlert
                v-if="tokensError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="tokensError"
              />

              <UAlert
                v-if="newlyIssuedRawToken"
                color="success"
                variant="subtle"
                icon="i-lucide-key-round"
                :title="t('feeds.rawTokenBanner')"
              >
                <template #description>
                  <div class="mt-2 space-y-2.5">
                    <div
                      class="break-all rounded-lg border border-default bg-default px-3 py-2 font-mono text-xs text-highlighted"
                    >
                      {{ newlyIssuedRawToken }}
                    </div>
                    <div class="flex flex-wrap gap-2">
                      <UButton
                        size="xs"
                        variant="soft"
                        color="neutral"
                        icon="i-lucide-copy"
                        @click="copyRawToken"
                      >
                        {{ t("common.copy") }}
                      </UButton>
                      <UButton
                        size="xs"
                        variant="soft"
                        icon="i-lucide-terminal"
                        @click="
                          openConnectWithToken(newlyIssuedRawToken ?? undefined)
                        "
                      >
                        {{ t("feeds.useInOnboarding") }}
                      </UButton>
                      <UButton
                        size="xs"
                        variant="ghost"
                        color="neutral"
                        icon="i-lucide-x"
                        @click="
                          newlyIssuedRawToken = null;
                          newlyIssuedTokenId = null;
                        "
                      >
                        {{ t("feeds.dismiss") }}
                      </UButton>
                    </div>
                  </div>
                </template>
              </UAlert>

              <UCard :ui="{ body: 'p-0' }">
                <TableSkeleton
                  v-if="(loadingTokens || !tokensLoaded) && tokens.length === 0"
                  :rows="3"
                  :columns="5"
                />

                <UEmpty
                  v-else-if="tokens.length === 0"
                  variant="naked"
                  icon="i-lucide-key-round"
                  :title="t('common.noData')"
                  class="py-10"
                />

                <UTable v-else :data="tokens" :columns="tokenColumns">
                  <template #name-cell="{ row }">
                    <div>
                      <div class="font-medium text-highlighted">
                        {{ row.original.name }}
                      </div>
                      <div class="font-mono text-xs text-muted">
                        {{ row.original.prefix }}…
                        <span v-if="row.original.scopes.length > 0">
                          · {{ row.original.scopes.join(", ") }}
                        </span>
                      </div>
                    </div>
                  </template>

                  <template #isExpired-cell="{ row }">
                    <StatusDot
                      :tone="
                        row.original.isExpired
                          ? 'error'
                          : row.original.graceUntil
                            ? 'warning'
                            : 'success'
                      "
                      :label="
                        row.original.isExpired
                          ? t('common.inactive')
                          : t('common.active')
                      "
                    />
                  </template>

                  <template #graceUntil-cell="{ row }">
                    <span class="font-mono text-xs text-muted tabular-nums">
                      {{ formatDateTime(row.original.graceUntil, locale) }}
                    </span>
                  </template>

                  <template #lastUsedAt-cell="{ row }">
                    <span class="font-mono text-xs text-muted tabular-nums">
                      {{ formatDateTime(row.original.lastUsedAt, locale) }}
                    </span>
                  </template>

                  <template #actions-cell="{ row }">
                    <div class="inline-flex items-center justify-end gap-1">
                      <UButton
                        size="xs"
                        variant="soft"
                        color="neutral"
                        icon="i-lucide-refresh-cw"
                        @click="openRotateModal(row.original)"
                      >
                        {{ t("feeds.rotate") }}
                      </UButton>
                      <UButton
                        size="xs"
                        color="error"
                        variant="ghost"
                        icon="i-lucide-trash-2"
                        :aria-label="t('feeds.revoke')"
                        @click="revokeTarget = row.original"
                      />
                    </div>
                  </template>
                </UTable>
              </UCard>
            </div>

            <!-- Settings Tab -->
            <div
              v-else-if="activeTab === 'settings' && canManageFeed"
              key="settings"
              class="max-w-3xl space-y-6"
            >
              <UCard :title="t('feeds.settingsTab')">
                <div v-if="loadingFeed" class="space-y-4" aria-busy="true">
                  <div class="space-y-2">
                    <USkeleton class="h-3.5 w-28" />
                    <USkeleton class="h-9 w-full" />
                  </div>
                  <div class="space-y-2">
                    <USkeleton class="h-3.5 w-24" />
                    <USkeleton class="h-16 w-full" />
                  </div>
                  <div class="grid gap-4 sm:grid-cols-2">
                    <div class="space-y-2">
                      <USkeleton class="h-3.5 w-24" />
                      <USkeleton class="h-9 w-full" />
                    </div>
                    <div class="space-y-2">
                      <USkeleton class="h-3.5 w-24" />
                      <USkeleton class="h-9 w-full" />
                    </div>
                  </div>
                  <USkeleton class="h-24 w-full rounded-lg" />
                  <div class="flex justify-end pt-2">
                    <USkeleton class="h-9 w-24" />
                  </div>
                </div>
                <form
                  v-else
                  class="space-y-4"
                  @submit.prevent="handleSaveSettings"
                >
                  <UFormField :label="t('feeds.displayName')" required>
                    <UInput
                      v-model="settingsForm.displayName"
                      required
                      class="w-full"
                    />
                  </UFormField>

                  <UFormField :label="t('common.description')">
                    <UTextarea
                      v-model="settingsForm.description"
                      :rows="2"
                      class="w-full"
                    />
                  </UFormField>

                  <div
                    class="grid gap-4"
                    :class="
                      feed?.feedType === 'Virtual' ? '' : 'sm:grid-cols-2'
                    "
                  >
                    <UFormField :label="t('feeds.authMode')">
                      <USelect
                        v-model="settingsForm.authMode"
                        :items="authModeOptions"
                        class="w-full"
                      />
                    </UFormField>

                    <UFormField
                      v-if="feed?.feedType !== 'Virtual'"
                      :label="t('feeds.deliveryMode')"
                    >
                      <USelect
                        v-model="settingsForm.deliveryMode"
                        :items="deliveryModeOptions"
                        class="w-full"
                      />
                    </UFormField>
                  </div>

                  <div
                    class="space-y-3 rounded-lg border border-default bg-muted/40 p-4"
                  >
                    <USwitch
                      v-model="settingsForm.allowAnonymousCatalog"
                      :label="t('feeds.allowAnonymousCatalog')"
                    />
                    <template v-if="feed?.feedType !== 'Virtual'">
                      <USwitch
                        v-model="settingsForm.requireFourEyesApproval"
                        :label="t('feeds.requireFourEyes')"
                      />
                      <USwitch
                        v-model="settingsForm.requireAuthenticode"
                        :label="t('feeds.requireAuthenticode')"
                      />
                      <USwitch
                        v-model="settingsForm.isImmutable"
                        :disabled="Boolean(feed?.isImmutable)"
                        :label="t('feeds.isImmutable')"
                        :description="
                          feed?.isImmutable
                            ? t('feeds.immutableLockedHint')
                            : undefined
                        "
                      />
                    </template>
                  </div>

                  <UFormField
                    v-if="
                      feed?.feedType !== 'Virtual' &&
                      settingsForm.requireAuthenticode
                    "
                    :label="t('feeds.allowedThumbprints')"
                    :help="t('feeds.allowedThumbprintsHint')"
                  >
                    <UTextarea
                      v-model="settingsForm.allowedThumbprintsText"
                      :rows="3"
                      class="w-full font-mono"
                    />
                  </UFormField>

                  <UFormField :label="t('feeds.allowedCidrs')">
                    <UTextarea
                      v-model="settingsForm.allowedCidrsText"
                      :rows="3"
                      class="w-full font-mono"
                    />
                  </UFormField>

                  <div class="flex justify-end pt-2">
                    <UButton type="submit" :loading="savingSettings">
                      {{ t("common.save") }}
                    </UButton>
                  </div>
                </form>
              </UCard>

              <UCard
                :title="t('feeds.dangerZone')"
                :description="t('feeds.dangerZoneDesc')"
                :ui="{ root: 'ring-error/30' }"
              >
                <div class="flex justify-end">
                  <UButton
                    color="error"
                    variant="soft"
                    icon="i-lucide-trash-2"
                    @click="deleteFeedOpen = true"
                  >
                    {{ t("feeds.deleteFeed") }}
                  </UButton>
                </div>
              </UCard>
            </div>
          </Transition>
        </div>

        <!-- Issue Token Modal -->
        <UModal
          v-model:open="issueTokenOpen"
          :title="t('feeds.issueToken')"
          :ui="{ content: 'sm:max-w-md' }"
        >
          <template #body>
            <form
              id="issue-token-form"
              class="space-y-4"
              @submit.prevent="handleIssueToken"
            >
              <UAlert
                v-if="issueTokenError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="issueTokenError"
              />
              <UFormField :label="t('feeds.tokenName')" required>
                <UInput
                  v-model="newTokenName"
                  placeholder="gpo-workstations"
                  required
                  autofocus
                  class="w-full"
                />
              </UFormField>

              <UFormField :label="t('feeds.tokenScopes')">
                <div class="flex flex-wrap gap-2">
                  <UButton
                    v-for="scope in tokenScopeOptions"
                    :key="scope"
                    type="button"
                    size="xs"
                    :variant="
                      newTokenScopes.includes(scope) ? 'solid' : 'outline'
                    "
                    :color="
                      newTokenScopes.includes(scope) ? 'primary' : 'neutral'
                    "
                    class="font-mono"
                    @click="toggleTokenScope(scope)"
                  >
                    {{ scope }}
                  </UButton>
                </div>
              </UFormField>
            </form>
          </template>

          <template #footer>
            <UButton
              variant="ghost"
              color="neutral"
              :disabled="issuingToken"
              @click="issueTokenOpen = false"
            >
              {{ t("common.cancel") }}
            </UButton>
            <UButton
              type="submit"
              form="issue-token-form"
              :loading="issuingToken"
            >
              {{ t("common.create") }}
            </UButton>
          </template>
        </UModal>

        <!-- Rotate Token Modal -->
        <UModal
          :open="Boolean(rotateTarget)"
          :title="t('feeds.rotateTitle')"
          :ui="{ content: 'sm:max-w-md' }"
          @update:open="
            (val) => {
              if (!val) rotateTarget = null;
            }
          "
        >
          <template #body>
            <form
              id="rotate-token-form"
              class="space-y-4"
              @submit.prevent="handleRotateToken"
            >
              <UAlert
                v-if="rotateError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="rotateError"
              />
              <UFormField :label="t('feeds.graceHours')" required>
                <UInput
                  v-model.number="rotateGraceHours"
                  type="number"
                  min="0"
                  max="2160"
                  step="1"
                  required
                  class="w-full font-mono tabular-nums"
                />
              </UFormField>
            </form>
          </template>

          <template #footer>
            <UButton
              variant="ghost"
              color="neutral"
              :disabled="rotating"
              @click="rotateTarget = null"
            >
              {{ t("common.cancel") }}
            </UButton>
            <UButton type="submit" form="rotate-token-form" :loading="rotating">
              {{ t("feeds.rotate") }}
            </UButton>
          </template>
        </UModal>

        <!-- Revoke Token Confirm -->
        <ConfirmModal
          :open="Boolean(revokeTarget)"
          :title="t('feeds.revokeConfirmTitle')"
          :description="
            t('feeds.revokeConfirmDesc', { name: revokeTarget?.name ?? '' })
          "
          :confirm-label="t('feeds.revoke')"
          :loading="revoking"
          @update:open="
            (val) => {
              if (!val) revokeTarget = null;
            }
          "
          @confirm="confirmRevokeToken"
        />

        <!-- Delete Feed Confirm -->
        <ConfirmModal
          v-model:open="deleteFeedOpen"
          :title="t('feeds.deleteConfirmTitle')"
          :description="
            t('feeds.deleteConfirmDesc', {
              name: feed?.displayName ?? feedSlug,
            })
          "
          :confirm-label="t('feeds.deleteFeed')"
          :loading="deletingFeed"
          @confirm="confirmDeleteFeed"
        />

        <ConnectSourceModal
          v-model:open="connectOpen"
          :feed-slug="feedSlug"
          :initial-token="connectToken"
        />
      </template>
    </UDashboardPanel>
  </div>
</template>
