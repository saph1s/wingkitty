<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import { apiClient, formatApiError, formatDateTime } from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type WatcherDto = components["schemas"]["WatcherDto"];
type UpstreamKind = components["schemas"]["UpstreamKind"];
type TestWatcherRegexResult =
  components["schemas"]["TestWatcherRegexResultDto"];

const props = defineProps<{
  feedId?: string | null;
  feedSlug: string;
  canPublish?: boolean;
}>();

const { t, locale } = useI18n();
const auth = useAuthStore();
const toast = useToast();

const watchers = ref<WatcherDto[]>([]);
const loading = ref(true);
const errorMsg = ref<string | null>(null);
const runningId = ref<string | null>(null);

const editorOpen = ref(false);
const saving = ref(false);
const editorError = ref<string | null>(null);
const editingWatcherId = ref<string | null>(null);
const editingHasSecret = ref(false);
const editingOriginalProvider = ref<UpstreamKind | null>(null);
const editingOriginalSourceUrl = ref<string | null>(null);
const canPublishTargetPackage = ref(false);

const testingRegex = ref(false);
const regexPreview = ref<TestWatcherRegexResult | null>(null);

const deleteTarget = ref<WatcherDto | null>(null);
const deleting = ref(false);

let loadReqId = 0;
let permReqId = 0;
let regexReqId = 0;
let permDebounceTimer: ReturnType<typeof setTimeout> | null = null;

const form = reactive({
  packageIdentifier: "",
  provider: "GitHub" as UpstreamKind,
  sourceUrl: "",
  assetRegex: "",
  secretToken: "",
  clearSecret: false,
  cronExpression: "0 0 */6 * * ?",
  autoPublish: false,
  enabled: true,
});

const providerOptions: UpstreamKind[] = ["GitHub", "GitLab"];

const columns = computed<TableColumn<WatcherDto>[]>(() => [
  { accessorKey: "packageIdentifier", header: t("watchers.colPackage") },
  { accessorKey: "provider", header: t("watchers.colProvider") },
  { accessorKey: "lastSeenVersion", header: t("watchers.colLastSeen") },
  { accessorKey: "cronExpression", header: t("watchers.colSchedule") },
  { accessorKey: "enabled", header: t("common.status") },
  {
    id: "actions",
    header: "",
    meta: { class: { th: "text-right", td: "text-right" } },
  },
]);

function extractOrigin(raw: string): string | null {
  try {
    return new URL(raw.trim()).origin.toLowerCase();
  } catch {
    return null;
  }
}

const showSecretOriginWarning = computed(() => {
  if (
    !editingWatcherId.value ||
    !editingHasSecret.value ||
    form.clearSecret ||
    form.secretToken.trim().length > 0
  ) {
    return false;
  }
  if (
    editingOriginalProvider.value &&
    form.provider !== editingOriginalProvider.value
  ) {
    return true;
  }
  const origOrigin = editingOriginalSourceUrl.value
    ? extractOrigin(editingOriginalSourceUrl.value)
    : null;
  const nextOrigin = extractOrigin(form.sourceUrl);
  return Boolean(origOrigin && nextOrigin && origOrigin !== nextOrigin);
});

const canEnableAutoPublish = computed(
  () => Boolean(props.canPublish) || canPublishTargetPackage.value,
);

const duplicateWatcherPackage = computed(() => {
  if (editingWatcherId.value) return false;
  const candidate = form.packageIdentifier.trim().toLowerCase();
  if (!candidate) return false;
  return watchers.value.some(
    (w) => w.packageIdentifier.toLowerCase() === candidate,
  );
});

watch(
  () => form.clearSecret,
  (cleared) => {
    if (cleared) form.secretToken = "";
  },
);

watch(
  () => [form.provider, form.sourceUrl, form.assetRegex],
  () => {
    regexReqId++;
    testingRegex.value = false;
    regexPreview.value = null;
  },
);

watch(
  () => form.packageIdentifier,
  (pkgId) => {
    if (!editorOpen.value || editingWatcherId.value) return;
    if (permDebounceTimer) clearTimeout(permDebounceTimer);
    permDebounceTimer = setTimeout(() => {
      void checkPackagePublishPermission(pkgId);
    }, 250);
  },
);

onBeforeUnmount(() => {
  if (permDebounceTimer) clearTimeout(permDebounceTimer);
});

async function checkPackagePublishPermission(packageId: string) {
  const reqId = ++permReqId;
  const userId = auth.session?.userId;
  if (!props.feedId || !userId || !packageId.trim()) {
    canPublishTargetPackage.value = Boolean(props.canPublish);
    return;
  }
  try {
    const { data } = await apiClient.GET("/api/v1/rbac/effective-permissions", {
      params: {
        query: {
          userId,
          feedId: props.feedId,
          packageIdentifier: packageId.trim(),
        },
      },
    });
    if (reqId !== permReqId) return;
    canPublishTargetPackage.value = Boolean(
      data?.effectivePermissions?.includes("package.publish"),
    );
  } catch {
    if (reqId !== permReqId) return;
    canPublishTargetPackage.value = Boolean(props.canPublish);
  }
}

async function loadWatchers() {
  const reqId = ++loadReqId;
  loading.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/watchers",
      {
        params: { path: { feedSlug: props.feedSlug } },
      },
    );
    if (reqId !== loadReqId) return;
    if (error) {
      errorMsg.value = formatApiError(error, t("watchers.loadFailed"));
      return;
    }
    watchers.value = data ?? [];
  } catch (err) {
    if (reqId !== loadReqId) return;
    errorMsg.value =
      err instanceof Error ? err.message : t("watchers.loadFailed");
  } finally {
    if (reqId === loadReqId) loading.value = false;
  }
}

function openCreate() {
  regexReqId++;
  testingRegex.value = false;
  editingWatcherId.value = null;
  editingHasSecret.value = false;
  editingOriginalProvider.value = null;
  editingOriginalSourceUrl.value = null;
  canPublishTargetPackage.value = Boolean(props.canPublish);
  editorError.value = null;
  regexPreview.value = null;
  form.packageIdentifier = "";
  form.provider = "GitHub";
  form.sourceUrl = "";
  form.assetRegex = "";
  form.secretToken = "";
  form.clearSecret = false;
  form.cronExpression = "0 0 */6 * * ?";
  form.autoPublish = false;
  form.enabled = true;
  editorOpen.value = true;
}

function openEdit(w: WatcherDto) {
  regexReqId++;
  testingRegex.value = false;
  editingWatcherId.value = w.id;
  editingHasSecret.value = w.hasSecret;
  editingOriginalProvider.value = w.provider;
  editingOriginalSourceUrl.value = w.sourceUrl;
  canPublishTargetPackage.value = Boolean(props.canPublish);
  editorError.value = null;
  regexPreview.value = null;
  form.packageIdentifier = w.packageIdentifier;
  form.provider = w.provider;
  form.sourceUrl = w.sourceUrl;
  form.assetRegex = w.assetRegex ?? "";
  form.secretToken = "";
  form.clearSecret = false;
  form.cronExpression = w.cronExpression;
  form.autoPublish = w.autoPublish;
  form.enabled = w.enabled;
  editorOpen.value = true;
  void checkPackagePublishPermission(w.packageIdentifier);
}

async function handleTestRegex() {
  if (!form.sourceUrl.trim()) return;
  const reqId = ++regexReqId;
  testingRegex.value = true;
  editorError.value = null;
  regexPreview.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/watchers/test-regex",
      {
        body: {
          provider: form.provider,
          sourceUrl: form.sourceUrl.trim(),
          assetRegex: form.assetRegex.trim() || null,
          secretToken: form.secretToken.trim() || null,
          feedSlug: props.feedSlug,
          watcherId:
            form.clearSecret || showSecretOriginWarning.value
              ? null
              : editingWatcherId.value,
          maxReleases: 5,
        },
      },
    );
    if (reqId !== regexReqId) return;
    if (error || !data) {
      editorError.value = formatApiError(error, t("watchers.testFailed"));
      return;
    }
    regexPreview.value = data;
  } catch (err) {
    if (reqId !== regexReqId) return;
    editorError.value =
      err instanceof Error ? err.message : t("watchers.testFailed");
  } finally {
    if (reqId === regexReqId) testingRegex.value = false;
  }
}

async function handleSave() {
  if (duplicateWatcherPackage.value) {
    editorError.value = t("watchers.duplicatePackageError");
    return;
  }
  saving.value = true;
  editorError.value = null;
  if (form.autoPublish && !props.canPublish) {
    await checkPackagePublishPermission(form.packageIdentifier);
  }
  try {
    const { error } = await apiClient.PUT("/api/v1/feeds/{feedSlug}/watchers", {
      params: { path: { feedSlug: props.feedSlug } },
      body: {
        packageIdentifier: form.packageIdentifier.trim(),
        provider: form.provider,
        sourceUrl: form.sourceUrl.trim(),
        assetRegex: form.assetRegex.trim() || null,
        secretToken: form.secretToken.trim() || null,
        clearSecret: form.clearSecret,
        cronExpression: form.cronExpression.trim(),
        autoPublish: form.autoPublish,
        enabled: form.enabled,
      },
    });
    if (error) {
      editorError.value = formatApiError(error, t("watchers.saveFailed"));
      return;
    }
    editorOpen.value = false;
    toast.add({
      title: t("watchers.savedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadWatchers();
  } catch (err) {
    editorError.value =
      err instanceof Error ? err.message : t("watchers.saveFailed");
  } finally {
    saving.value = false;
  }
}

async function runNow(w: WatcherDto) {
  runningId.value = w.id;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/watchers/{watcherId}/run",
      {
        params: { path: { feedSlug: props.feedSlug, watcherId: w.id } },
        body: { force: false },
      },
    );
    if (error || !data) {
      errorMsg.value = formatApiError(error, t("watchers.runFailed"));
      return;
    }
    const matchedCount = Number(data.matchedAssetCount);
    const hasImport = Boolean(data.importedVersion) || matchedCount > 0;
    const noAssets = data.newVersionDetected && matchedCount === 0;
    toast.add({
      title: hasImport
        ? t(
            "watchers.runNewVersion",
            {
              version: data.detectedVersion ?? "",
              count: matchedCount,
            },
            matchedCount,
          )
        : noAssets
          ? t("watchers.runNoAssetsMatched", {
              version: data.detectedVersion ?? "",
            })
          : t("watchers.runUpToDate"),
      description: data.message ?? undefined,
      icon: hasImport
        ? "i-lucide-download"
        : noAssets
          ? "i-lucide-circle-alert"
          : "i-lucide-check",
      color: hasImport ? "success" : noAssets ? "warning" : "neutral",
    });
    await loadWatchers();
  } catch (err) {
    errorMsg.value =
      err instanceof Error ? err.message : t("watchers.runFailed");
  } finally {
    runningId.value = null;
  }
}

async function confirmDelete() {
  if (!deleteTarget.value) return;
  deleting.value = true;
  try {
    const { error } = await apiClient.DELETE(
      "/api/v1/feeds/{feedSlug}/watchers/{watcherId}",
      {
        params: {
          path: { feedSlug: props.feedSlug, watcherId: deleteTarget.value.id },
        },
      },
    );
    if (error) {
      errorMsg.value = formatApiError(error, t("watchers.deleteFailed"));
      deleteTarget.value = null;
      return;
    }
    deleteTarget.value = null;
    toast.add({
      title: t("watchers.deletedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadWatchers();
  } catch (err) {
    deleteTarget.value = null;
    errorMsg.value =
      err instanceof Error ? err.message : t("watchers.deleteFailed");
  } finally {
    deleting.value = false;
  }
}

onMounted(() => {
  void loadWatchers();
});

watch(
  () => props.feedSlug,
  () => {
    void loadWatchers();
  },
);
</script>

<template>
  <div class="space-y-4">
    <div class="flex flex-wrap items-center justify-between gap-4">
      <div>
        <h2 class="text-sm font-medium text-highlighted">
          {{ t("watchers.title") }}
        </h2>
        <p class="mt-0.5 text-xs text-muted">
          {{ t("watchers.subtitle") }}
        </p>
      </div>
      <UButton size="sm" icon="i-lucide-plus" @click="openCreate">
        {{ t("watchers.createButton") }}
      </UButton>
    </div>

    <UAlert
      v-if="errorMsg"
      color="error"
      variant="subtle"
      icon="i-lucide-circle-alert"
      :description="errorMsg"
    />

    <UCard :ui="{ body: 'p-0 overflow-x-auto' }">
      <TableSkeleton
        v-if="loading && watchers.length === 0"
        :rows="3"
        :columns="6"
      />

      <UEmpty
        v-else-if="watchers.length === 0"
        variant="naked"
        icon="i-lucide-radar"
        :title="t('watchers.emptyTitle')"
        :description="t('watchers.emptyDesc')"
        class="py-10"
      />

      <UTable v-else :data="watchers" :columns="columns">
        <template #packageIdentifier-cell="{ row }">
          <div class="max-w-xs min-w-0">
            <div
              class="truncate font-mono text-xs font-medium text-highlighted"
            >
              {{ row.original.packageIdentifier }}
            </div>
            <div
              class="truncate font-mono text-xs text-muted"
              :title="row.original.sourceUrl"
            >
              {{ row.original.sourceUrl }}
            </div>
          </div>
        </template>

        <template #provider-cell="{ row }">
          <div class="flex items-center gap-1.5">
            <UBadge size="xs" color="neutral" variant="subtle">
              {{ row.original.provider }}
            </UBadge>
            <UIcon
              v-if="row.original.hasSecret"
              name="i-lucide-lock"
              role="img"
              :aria-label="t('watchers.secretStored')"
              :title="t('watchers.secretStored')"
              class="size-3.5 text-muted"
            />
          </div>
        </template>

        <template #lastSeenVersion-cell="{ row }">
          <div class="font-mono text-xs tabular-nums">
            <div class="text-highlighted">
              {{ row.original.lastSeenVersion ?? "—" }}
            </div>
            <div v-if="row.original.lastCheckedAt" class="text-muted">
              {{ formatDateTime(row.original.lastCheckedAt, locale) }}
            </div>
          </div>
        </template>

        <template #cronExpression-cell="{ row }">
          <span class="font-mono text-xs text-muted">
            {{ row.original.cronExpression }}
          </span>
        </template>

        <template #enabled-cell="{ row }">
          <StatusDot
            :tone="row.original.enabled ? 'success' : 'neutral'"
            :label="
              row.original.enabled ? t('common.enabled') : t('common.disabled')
            "
          />
        </template>

        <template #actions-cell="{ row }">
          <div class="inline-flex items-center justify-end gap-1">
            <UButton
              size="xs"
              variant="soft"
              color="neutral"
              icon="i-lucide-play"
              :loading="runningId === row.original.id"
              @click="runNow(row.original)"
            >
              {{ t("watchers.runNow") }}
            </UButton>
            <UButton
              size="xs"
              variant="ghost"
              color="neutral"
              icon="i-lucide-pencil"
              :aria-label="t('common.edit')"
              @click="openEdit(row.original)"
            />
            <UButton
              size="xs"
              color="error"
              variant="ghost"
              icon="i-lucide-trash-2"
              :aria-label="t('common.delete')"
              @click="deleteTarget = row.original"
            />
          </div>
        </template>
      </UTable>
    </UCard>

    <UModal
      v-model:open="editorOpen"
      :title="
        editingWatcherId ? t('watchers.editTitle') : t('watchers.createTitle')
      "
      :ui="{ content: 'sm:max-w-2xl' }"
    >
      <template #body>
        <form
          id="watcher-editor-form"
          class="space-y-4"
          @submit.prevent="handleSave"
        >
          <UAlert
            v-if="editorError"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="editorError"
          />

          <UAlert
            v-if="duplicateWatcherPackage"
            color="warning"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="t('watchers.duplicatePackageError')"
          />

          <div class="grid gap-4 sm:grid-cols-2">
            <UFormField
              :label="t('publish.packageIdentifier')"
              :help="t('watchers.packageMustExistHint')"
              required
            >
              <UInput
                v-model="form.packageIdentifier"
                placeholder="Contoso.Tool"
                required
                :disabled="Boolean(editingWatcherId)"
                class="w-full font-mono"
                @blur="checkPackagePublishPermission(form.packageIdentifier)"
              />
            </UFormField>
            <UFormField :label="t('watchers.colProvider')" required>
              <USelect
                v-model="form.provider"
                :items="providerOptions"
                class="w-full"
              />
            </UFormField>
          </div>

          <UFormField
            :label="t('watchers.sourceUrl')"
            :help="t('watchers.sourceUrlHint')"
            required
          >
            <UInput
              v-model="form.sourceUrl"
              type="url"
              placeholder="https://github.com/owner/repo"
              required
              class="w-full font-mono"
            />
          </UFormField>

          <UFormField
            :label="t('watchers.assetRegex')"
            :help="t('watchers.assetRegexHint')"
          >
            <div class="flex flex-wrap items-center gap-2">
              <UInput
                v-model="form.assetRegex"
                placeholder=".*x64.*\.msi$"
                class="min-w-64 flex-1 font-mono"
              />
              <UButton
                type="button"
                size="sm"
                variant="soft"
                color="neutral"
                icon="i-lucide-flask-conical"
                :loading="testingRegex"
                :disabled="!form.sourceUrl.trim()"
                @click="handleTestRegex"
              >
                {{ t("watchers.testRegex") }}
              </UButton>
            </div>
          </UFormField>

          <div
            v-if="regexPreview"
            class="max-h-56 space-y-2 overflow-auto rounded-lg border border-default bg-muted/40 p-3 text-xs"
          >
            <div class="font-medium text-highlighted">
              {{
                t("watchers.testSummary", {
                  releases: regexPreview.totalReleases,
                  matched: regexPreview.totalMatchedAssets,
                })
              }}
            </div>
            <div
              v-for="rel in regexPreview.releases"
              :key="rel.tagName"
              class="space-y-1 border-t border-default pt-2"
            >
              <div class="flex items-center justify-between gap-2 font-mono">
                <span class="font-medium text-highlighted">
                  {{ rel.tagName }}
                </span>
                <span class="text-muted">v{{ rel.version }}</span>
              </div>
              <div
                v-for="(asset, idx) in rel.assets"
                :key="asset.downloadUrl || `${asset.name}-${idx}`"
                class="flex items-center gap-2 font-mono"
                :class="asset.matched ? 'text-success' : 'text-dimmed'"
              >
                <UIcon
                  :name="asset.matched ? 'i-lucide-check' : 'i-lucide-minus'"
                  class="size-3.5 shrink-0"
                />
                <span class="truncate">{{ asset.name }}</span>
              </div>
            </div>
          </div>

          <UAlert
            v-if="duplicateWatcherPackage"
            color="warning"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="t('watchers.duplicatePackageError')"
          />

          <div class="grid gap-4 sm:grid-cols-2">
            <UFormField :label="t('watchers.colSchedule')" required>
              <UInput
                v-model="form.cronExpression"
                required
                class="w-full font-mono"
              />
            </UFormField>
            <UFormField
              :label="t('watchers.secretToken')"
              :help="
                editingHasSecret && !form.clearSecret
                  ? t('watchers.secretKeepHint')
                  : undefined
              "
            >
              <UInput
                v-model="form.secretToken"
                type="password"
                autocomplete="new-password"
                :disabled="form.clearSecret"
                class="w-full font-mono"
              />
            </UFormField>
          </div>

          <UAlert
            v-if="showSecretOriginWarning"
            color="warning"
            variant="subtle"
            icon="i-lucide-lock"
            :description="t('watchers.secretOriginHint')"
          />

          <div
            class="space-y-3 rounded-lg border border-default bg-muted/40 p-3"
          >
            <USwitch v-model="form.enabled" :label="t('common.enabled')" />
            <USwitch
              v-model="form.autoPublish"
              :disabled="!canEnableAutoPublish && !form.autoPublish"
              :label="t('watchers.autoPublish')"
              :description="t('watchers.autoPublishDesc')"
            />
            <USwitch
              v-if="editingHasSecret"
              v-model="form.clearSecret"
              :label="t('watchers.clearSecret')"
            />
          </div>
        </form>
      </template>

      <template #footer>
        <UButton
          variant="ghost"
          color="neutral"
          :disabled="saving"
          @click="editorOpen = false"
        >
          {{ t("common.cancel") }}
        </UButton>
        <UButton
          type="submit"
          form="watcher-editor-form"
          :loading="saving"
          :disabled="saving || duplicateWatcherPackage"
        >
          {{ t("common.save") }}
        </UButton>
      </template>
    </UModal>

    <ConfirmModal
      :open="Boolean(deleteTarget)"
      :title="t('watchers.deleteTitle')"
      :description="
        t('watchers.deleteDesc', { id: deleteTarget?.packageIdentifier ?? '' })
      "
      :confirm-label="t('common.delete')"
      :loading="deleting"
      @update:open="
        (val) => {
          if (!val) deleteTarget = null;
        }
      "
      @confirm="confirmDelete"
    />
  </div>
</template>
