<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import {
  apiClient,
  copyToClipboard,
  formatApiError,
  formatDateTime,
} from "~/api/client";
import type { components } from "~/api/schema";

type GitOpsRepo = components["schemas"]["GitOpsRepositoryDto"];
type UpstreamKind = components["schemas"]["UpstreamKind"];

const props = defineProps<{
  feedSlug: string;
  canPublish?: boolean;
}>();

const { t, locale } = useI18n();
const toast = useToast();

const repos = ref<GitOpsRepo[]>([]);
const loading = ref(true);
const errorMsg = ref<string | null>(null);
const syncingId = ref<string | null>(null);
const lastSyncMessages = ref<{
  hasErrors: boolean;
  repoId: string;
  repoName: string;
  messages: string[];
} | null>(null);

const editorOpen = ref(false);
const saving = ref(false);
const editorError = ref<string | null>(null);
const editingRepo = ref<GitOpsRepo | null>(null);

const deleteTarget = ref<GitOpsRepo | null>(null);
const deleting = ref(false);

let loadReqId = 0;

const form = reactive({
  name: "",
  provider: "GitHub" as UpstreamKind,
  repositoryUrl: "",
  branch: "main",
  manifestsPath: "manifests",
  webhookSecret: "",
  accessToken: "",
  clearAccessToken: false,
  autoPublish: false,
  enabled: true,
});

const providerOptions: UpstreamKind[] = ["GitHub", "GitLab"];

const columns = computed<TableColumn<GitOpsRepo>[]>(() => [
  { accessorKey: "name", header: t("gitops.colRepo") },
  { accessorKey: "branch", header: t("gitops.colBranch") },
  { accessorKey: "lastCommitSha", header: t("gitops.colLastSync") },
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
  const repo = editingRepo.value;
  if (
    !repo ||
    !repo.hasAccessToken ||
    form.clearAccessToken ||
    form.accessToken.trim().length > 0
  ) {
    return false;
  }
  if (form.provider !== repo.provider) return true;
  const origOrigin = extractOrigin(repo.repositoryUrl);
  const nextOrigin = extractOrigin(form.repositoryUrl);
  return Boolean(origOrigin && nextOrigin && origOrigin !== nextOrigin);
});

watch(
  () => form.clearAccessToken,
  (cleared) => {
    if (cleared) form.accessToken = "";
  },
);

function webhookUrlFor(repoId: string): string {
  const origin = typeof window !== "undefined" ? window.location.origin : "";
  return `${origin}/api/v1/gitops/webhooks/${repoId}`;
}

async function copyWebhook(repoId: string) {
  const ok = await copyToClipboard(webhookUrlFor(repoId));
  toast.add({
    title: ok
      ? t("common.copiedToClipboard")
      : t("common.clipboardUnavailable"),
    icon: ok ? "i-lucide-check" : "i-lucide-circle-alert",
    color: ok ? "success" : "warning",
  });
}

async function loadRepos() {
  const reqId = ++loadReqId;
  loading.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/gitops",
      {
        params: { path: { feedSlug: props.feedSlug } },
      },
    );
    if (reqId !== loadReqId) return;
    if (error) {
      errorMsg.value = formatApiError(error, t("gitops.loadFailed"));
      return;
    }
    repos.value = data ?? [];
  } catch (err) {
    if (reqId !== loadReqId) return;
    errorMsg.value =
      err instanceof Error ? err.message : t("gitops.loadFailed");
  } finally {
    if (reqId === loadReqId) loading.value = false;
  }
}

function openCreate() {
  editingRepo.value = null;
  editorError.value = null;
  form.name = "";
  form.provider = "GitHub";
  form.repositoryUrl = "";
  form.branch = "main";
  form.manifestsPath = "manifests";
  form.webhookSecret = "";
  form.accessToken = "";
  form.clearAccessToken = false;
  form.autoPublish = false;
  form.enabled = true;
  editorOpen.value = true;
}

function openEdit(repo: GitOpsRepo) {
  editingRepo.value = repo;
  editorError.value = null;
  form.name = repo.name;
  form.provider = repo.provider;
  form.repositoryUrl = repo.repositoryUrl;
  form.branch = repo.branch;
  form.manifestsPath = repo.manifestsPath;
  form.webhookSecret = "";
  form.accessToken = "";
  form.clearAccessToken = false;
  form.autoPublish = repo.autoPublish;
  form.enabled = repo.enabled;
  editorOpen.value = true;
}

async function handleSave() {
  if (!editingRepo.value && !form.webhookSecret.trim()) {
    editorError.value = t("gitops.webhookSecretRequired");
    return;
  }
  saving.value = true;
  editorError.value = null;
  const body = {
    name: form.name.trim(),
    provider: form.provider,
    repositoryUrl: form.repositoryUrl.trim(),
    branch: form.branch.trim() || "main",
    manifestsPath: form.manifestsPath.trim(),
    webhookSecret: form.webhookSecret.trim() || null,
    accessToken: form.accessToken.trim() || null,
    clearAccessToken: form.clearAccessToken,
    autoPublish: form.autoPublish,
    enabled: form.enabled,
  };
  try {
    const res = editingRepo.value
      ? await apiClient.PUT("/api/v1/feeds/{feedSlug}/gitops/{repoId}", {
          params: {
            path: { feedSlug: props.feedSlug, repoId: editingRepo.value.id },
          },
          body,
        })
      : await apiClient.POST("/api/v1/feeds/{feedSlug}/gitops", {
          params: { path: { feedSlug: props.feedSlug } },
          body,
        });

    if (res.error) {
      editorError.value = formatApiError(res.error, t("gitops.saveFailed"));
      return;
    }
    editorOpen.value = false;
    toast.add({
      title: t("gitops.savedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadRepos();
  } catch (err) {
    editorError.value =
      err instanceof Error ? err.message : t("gitops.saveFailed");
  } finally {
    saving.value = false;
  }
}

async function syncNow(repo: GitOpsRepo) {
  syncingId.value = repo.id;
  errorMsg.value = null;
  lastSyncMessages.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/gitops/{repoId}/sync",
      {
        params: { path: { feedSlug: props.feedSlug, repoId: repo.id } },
      },
    );
    if (error || !data) {
      errorMsg.value = formatApiError(error, t("gitops.syncFailed"));
      return;
    }
    const hasErrors = Number(data.errorCount) > 0;
    if (data.messages.length > 0) {
      lastSyncMessages.value = {
        hasErrors,
        repoId: repo.id,
        repoName: repo.name,
        messages: data.messages,
      };
    }
    toast.add({
      title: t("gitops.syncSummary", {
        imported: data.importedCount,
        skipped: data.skippedExistingCount,
        errors: data.errorCount,
      }),
      icon: hasErrors ? "i-lucide-circle-alert" : "i-lucide-check",
      color: hasErrors ? "warning" : "success",
    });
    await loadRepos();
  } catch (err) {
    errorMsg.value =
      err instanceof Error ? err.message : t("gitops.syncFailed");
  } finally {
    syncingId.value = null;
  }
}

async function confirmDelete() {
  if (!deleteTarget.value) return;
  const deletedId = deleteTarget.value.id;
  deleting.value = true;
  try {
    const { error } = await apiClient.DELETE(
      "/api/v1/feeds/{feedSlug}/gitops/{repoId}",
      {
        params: {
          path: { feedSlug: props.feedSlug, repoId: deletedId },
        },
      },
    );
    if (error) {
      errorMsg.value = formatApiError(error, t("gitops.deleteFailed"));
      deleteTarget.value = null;
      return;
    }
    if (lastSyncMessages.value?.repoId === deletedId) {
      lastSyncMessages.value = null;
    }
    deleteTarget.value = null;
    toast.add({
      title: t("gitops.deletedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadRepos();
  } catch (err) {
    deleteTarget.value = null;
    errorMsg.value =
      err instanceof Error ? err.message : t("gitops.deleteFailed");
  } finally {
    deleting.value = false;
  }
}

onMounted(() => {
  void loadRepos();
});

watch(
  () => props.feedSlug,
  () => {
    lastSyncMessages.value = null;
    void loadRepos();
  },
);
</script>

<template>
  <div class="space-y-4">
    <div class="flex flex-wrap items-center justify-between gap-4">
      <div>
        <h2 class="text-sm font-medium text-highlighted">
          {{ t("gitops.title") }}
        </h2>
        <p class="mt-0.5 text-xs text-muted">
          {{ t("gitops.subtitle") }}
        </p>
      </div>
      <UButton size="sm" icon="i-lucide-plus" @click="openCreate">
        {{ t("gitops.createButton") }}
      </UButton>
    </div>

    <UAlert
      v-if="errorMsg"
      color="error"
      variant="subtle"
      icon="i-lucide-circle-alert"
      :description="errorMsg"
    />

    <UAlert
      v-if="lastSyncMessages"
      :color="lastSyncMessages.hasErrors ? 'warning' : 'neutral'"
      variant="subtle"
      icon="i-lucide-info"
      :title="`${t('gitops.syncWarningsTitle')} — ${lastSyncMessages.repoName}`"
    >
      <template #description>
        <ul class="mt-1.5 list-disc space-y-1 pl-4 font-mono text-xs">
          <li v-for="(msg, idx) in lastSyncMessages.messages" :key="idx">
            {{ msg }}
          </li>
        </ul>
      </template>
    </UAlert>

    <UCard :ui="{ body: 'p-0 overflow-x-auto' }">
      <TableSkeleton
        v-if="loading && repos.length === 0"
        :rows="3"
        :columns="5"
      />

      <UEmpty
        v-else-if="repos.length === 0"
        variant="naked"
        icon="i-lucide-git-branch"
        :title="t('gitops.emptyTitle')"
        :description="t('gitops.emptyDesc')"
        class="py-10"
      />

      <UTable v-else :data="repos" :columns="columns">
        <template #name-cell="{ row }">
          <div class="max-w-xs min-w-0">
            <div class="flex items-center gap-2">
              <span class="truncate font-medium text-highlighted">
                {{ row.original.name }}
              </span>
              <UBadge size="xs" color="neutral" variant="subtle">
                {{ row.original.provider }}
              </UBadge>
            </div>
            <div
              class="truncate font-mono text-xs text-muted"
              :title="row.original.repositoryUrl"
            >
              {{ row.original.repositoryUrl }}
            </div>
          </div>
        </template>

        <template #branch-cell="{ row }">
          <div class="font-mono text-xs">
            <div class="text-highlighted">{{ row.original.branch }}</div>
            <div class="text-muted">
              {{
                row.original.manifestsPath
                  ? `/${row.original.manifestsPath}`
                  : "."
              }}
            </div>
          </div>
        </template>

        <template #lastCommitSha-cell="{ row }">
          <div class="font-mono text-xs tabular-nums">
            <div class="text-highlighted">
              {{
                row.original.lastCommitSha
                  ? row.original.lastCommitSha.slice(0, 10)
                  : "—"
              }}
            </div>
            <div v-if="row.original.lastSyncedAt" class="text-muted">
              {{ formatDateTime(row.original.lastSyncedAt, locale) }}
            </div>
            <div
              v-if="row.original.lastStatus"
              class="max-w-xs truncate text-dimmed"
              :title="row.original.lastStatus"
            >
              {{ row.original.lastStatus }}
            </div>
          </div>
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
              variant="ghost"
              color="neutral"
              icon="i-lucide-webhook"
              :title="t('gitops.copyWebhook')"
              :aria-label="t('gitops.copyWebhook')"
              @click="copyWebhook(row.original.id)"
            />
            <UButton
              size="xs"
              variant="soft"
              color="neutral"
              icon="i-lucide-refresh-cw"
              :loading="syncingId === row.original.id"
              @click="syncNow(row.original)"
            >
              {{ t("gitops.syncNow") }}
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
      :title="editingRepo ? t('gitops.editTitle') : t('gitops.createTitle')"
      :ui="{ content: 'sm:max-w-xl' }"
    >
      <template #body>
        <form
          id="gitops-editor-form"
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

          <div class="grid gap-4 sm:grid-cols-2">
            <UFormField :label="t('common.name')" required>
              <UInput
                v-model="form.name"
                placeholder="corp-manifests"
                required
                class="w-full"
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

          <UFormField :label="t('gitops.repositoryUrl')" required>
            <UInput
              v-model="form.repositoryUrl"
              type="url"
              placeholder="https://github.com/org/winget-manifests"
              required
              class="w-full font-mono"
            />
          </UFormField>

          <div class="grid gap-4 sm:grid-cols-2">
            <UFormField :label="t('gitops.branch')" required>
              <UInput v-model="form.branch" required class="w-full font-mono" />
            </UFormField>
            <UFormField :label="t('gitops.manifestsPath')">
              <UInput
                v-model="form.manifestsPath"
                placeholder="manifests"
                class="w-full font-mono"
              />
            </UFormField>
          </div>

          <div class="grid gap-4 sm:grid-cols-2">
            <UFormField
              :label="t('gitops.webhookSecret')"
              :required="!editingRepo"
              :help="
                editingRepo?.hasWebhookSecret
                  ? t('gitops.secretKeepHint')
                  : undefined
              "
            >
              <UInput
                v-model="form.webhookSecret"
                type="password"
                autocomplete="new-password"
                :required="!editingRepo"
                class="w-full font-mono"
              />
            </UFormField>
            <UFormField
              :label="t('gitops.accessToken')"
              :help="
                editingRepo?.hasAccessToken && !form.clearAccessToken
                  ? t('gitops.secretKeepHint')
                  : undefined
              "
            >
              <UInput
                v-model="form.accessToken"
                type="password"
                autocomplete="new-password"
                :disabled="form.clearAccessToken"
                class="w-full font-mono"
              />
            </UFormField>
          </div>

          <UAlert
            v-if="showSecretOriginWarning"
            color="warning"
            variant="subtle"
            icon="i-lucide-lock"
            :description="t('gitops.secretOriginHint')"
          />

          <div
            class="space-y-3 rounded-lg border border-default bg-muted/40 p-3"
          >
            <USwitch v-model="form.enabled" :label="t('common.enabled')" />
            <USwitch
              v-model="form.autoPublish"
              :disabled="!props.canPublish && !form.autoPublish"
              :label="t('gitops.autoPublish')"
              :description="t('gitops.autoPublishDesc')"
            />
            <p
              v-if="!props.canPublish && editingRepo?.autoPublish"
              class="text-xs text-muted"
            >
              {{ t("gitops.autoPublishEditHint") }}
            </p>
            <USwitch
              v-if="editingRepo?.hasAccessToken"
              v-model="form.clearAccessToken"
              :label="t('gitops.clearAccessToken')"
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
        <UButton type="submit" form="gitops-editor-form" :loading="saving">
          {{ t("common.save") }}
        </UButton>
      </template>
    </UModal>

    <ConfirmModal
      :open="Boolean(deleteTarget)"
      :title="t('gitops.deleteTitle')"
      :description="t('gitops.deleteDesc', { name: deleteTarget?.name ?? '' })"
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
