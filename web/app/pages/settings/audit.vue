<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import {
  apiClient,
  copyToClipboard,
  formatApiError,
  formatDateTime,
  formatNumber,
} from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type AuditEventDto = components["schemas"]["AuditEventDto"];
type AuditCheckpointDto = components["schemas"]["AuditCheckpointDto"];
type VerificationResult = components["schemas"]["AuditChainVerificationResult"];

const { t, locale } = useI18n();
const toast = useToast();
const auth = useAuthStore();

useHead(() => ({
  title: t("audit.title"),
}));

const activeTab = ref("events");
const events = ref<AuditEventDto[]>([]);
const totalCount = ref(0);
const page = ref(1);
const pageSize = 50;
const loadingEvents = ref(true);

const checkpoints = ref<AuditCheckpointDto[]>([]);
const loadingCheckpoints = ref(false);
const verification = ref<VerificationResult | null>(null);
const verifying = ref(false);
const sealing = ref(false);
const errorMsg = ref<string | null>(null);

const filterAction = ref("");
const filterResourceType = ref("");
const filterActor = ref("");

const hasActiveFilters = computed(
  () =>
    Boolean(filterAction.value.trim()) ||
    Boolean(filterResourceType.value.trim()) ||
    Boolean(filterActor.value.trim()),
);

const tabs = computed(() => [
  {
    label: t("audit.tabEvents"),
    value: "events",
    icon: "i-lucide-scroll-text",
  },
  {
    label: t("audit.tabCheckpoints"),
    value: "checkpoints",
    icon: "i-lucide-shield-check",
  },
]);

const eventColumns = computed<TableColumn<AuditEventDto>[]>(() => [
  { accessorKey: "timestamp", header: t("audit.colTimestamp") },
  { accessorKey: "actorName", header: t("audit.colActor") },
  { accessorKey: "action", header: t("audit.colAction") },
  { accessorKey: "resourceId", header: t("audit.colResource") },
  { accessorKey: "sourceIp", header: t("audit.colIp") },
  { accessorKey: "entryHashSha512", header: t("audit.colHash") },
]);

const checkpointColumns = computed<TableColumn<AuditCheckpointDto>[]>(() => [
  { accessorKey: "createdAt", header: t("audit.colTimestamp") },
  { accessorKey: "algorithm", header: t("audit.colAlgorithm") },
  { accessorKey: "signingKeyId", header: t("audit.colKeyId") },
  {
    accessorKey: "eventCount",
    header: t("audit.colEventCount"),
    meta: { class: { th: "text-right", td: "text-right" } },
  },
  { accessorKey: "headHashSha512", header: t("audit.colHash") },
]);

const verificationDescription = computed(() => {
  if (!verification.value) return "";
  const base = t("audit.verifySummary", {
    events: formatNumber(verification.value.checkedEvents, locale.value),
    checkpoints: formatNumber(
      verification.value.checkedCheckpoints,
      locale.value,
    ),
  });
  if (verification.value.isValid) return base;
  return `${base} · ${t("audit.verifyBrokenDetail", {
    brokenEvents: formatNumber(
      verification.value.brokenEventIds.length,
      locale.value,
    ),
    invalidCheckpoints: formatNumber(
      verification.value.invalidCheckpointIds.length,
      locale.value,
    ),
  })}`;
});

async function loadEvents() {
  loadingEvents.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.GET("/api/v1/audit/events", {
      params: {
        query: {
          action: filterAction.value.trim() || undefined,
          resourceType: filterResourceType.value.trim() || undefined,
          actor: filterActor.value.trim() || undefined,
          page: page.value,
          pageSize,
        },
      },
    });
    if (error || !data) {
      errorMsg.value = formatApiError(error);
      return;
    }
    events.value = data.items;
    totalCount.value = Number(data.totalCount);
  } finally {
    loadingEvents.value = false;
  }
}

async function loadCheckpoints() {
  loadingCheckpoints.value = true;
  try {
    const { data, error } = await apiClient.GET("/api/v1/audit/checkpoints");
    if (error) {
      errorMsg.value = formatApiError(error);
      return;
    }
    checkpoints.value = data ?? [];
  } finally {
    loadingCheckpoints.value = false;
  }
}

async function verifyChain() {
  verifying.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.POST("/api/v1/audit/verify");
    if (error || !data) {
      errorMsg.value = formatApiError(error);
      return;
    }
    verification.value = data;
    toast.add({
      title: data.isValid
        ? t("audit.verifyValidToast")
        : t("audit.verifyBrokenToast"),
      icon: data.isValid ? "i-lucide-shield-check" : "i-lucide-shield-alert",
      color: data.isValid ? "success" : "error",
    });
  } finally {
    verifying.value = false;
  }
}

async function sealCheckpoint() {
  sealing.value = true;
  errorMsg.value = null;
  try {
    const { data, error, response } = await apiClient.POST(
      "/api/v1/audit/checkpoints",
    );
    if (error) {
      errorMsg.value = formatApiError(error);
      return;
    }
    if (response.status === 204 || !data) {
      toast.add({
        title: t("audit.checkpointNoNewEvents"),
        icon: "i-lucide-info",
        color: "neutral",
      });
      return;
    }
    toast.add({
      title: t("audit.checkpointSealedToast"),
      icon: "i-lucide-lock",
      color: "success",
    });
    await loadCheckpoints();
  } finally {
    sealing.value = false;
  }
}

function downloadExport(format: "jsonl" | "syslog") {
  const params = new URLSearchParams({ format });
  if (filterAction.value.trim())
    params.set("action", filterAction.value.trim());
  if (filterResourceType.value.trim()) {
    params.set("resourceType", filterResourceType.value.trim());
  }
  if (filterActor.value.trim()) params.set("actor", filterActor.value.trim());
  const link = document.createElement("a");
  link.href = `/api/v1/audit/export?${params.toString()}`;
  link.rel = "noopener";
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
}

function applyFilters() {
  if (page.value !== 1) page.value = 1;
  else void loadEvents();
}

function clearFilters() {
  filterAction.value = "";
  filterResourceType.value = "";
  filterActor.value = "";
  applyFilters();
}

async function copyHash(value: string) {
  const ok = await copyToClipboard(value);
  toast.add({
    title: ok
      ? t("common.copiedToClipboard")
      : t("common.clipboardUnavailable"),
    icon: ok ? "i-lucide-check" : "i-lucide-circle-alert",
    color: ok ? "success" : "warning",
  });
}

watch(page, () => {
  void loadEvents();
});

watch(activeTab, (tab) => {
  if (tab === "checkpoints") void loadCheckpoints();
});

onMounted(() => {
  void loadEvents();
  void loadCheckpoints();
});
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="audit">
      <template #header>
        <UDashboardNavbar :title="t('audit.title')">
          <template #leading>
            <UDashboardSidebarCollapse />
          </template>

          <template #right>
            <UButton
              size="sm"
              variant="soft"
              color="neutral"
              icon="i-lucide-download"
              @click="downloadExport('jsonl')"
            >
              JSONL
            </UButton>
            <UButton
              size="sm"
              variant="soft"
              color="neutral"
              icon="i-lucide-file-text"
              @click="downloadExport('syslog')"
            >
              Syslog
            </UButton>
            <UButton
              v-if="auth.canManageAuditCheckpoints"
              size="sm"
              variant="soft"
              icon="i-lucide-lock"
              :loading="sealing"
              @click="sealCheckpoint"
            >
              {{ t("audit.sealCheckpoint") }}
            </UButton>
            <UButton
              size="sm"
              icon="i-lucide-shield-check"
              :loading="verifying"
              @click="verifyChain"
            >
              {{ t("audit.verifyChain") }}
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

          <UAlert
            v-if="verification"
            :color="verification.isValid ? 'success' : 'error'"
            variant="subtle"
            :icon="
              verification.isValid
                ? 'i-lucide-shield-check'
                : 'i-lucide-shield-alert'
            "
            :title="
              verification.isValid
                ? t('audit.verifyValidTitle')
                : t('audit.verifyBrokenTitle')
            "
            :description="verificationDescription"
          />

          <Transition name="wk-tab" mode="out-in">
            <div v-if="activeTab === 'events'" key="events" class="space-y-4">
              <form
                class="flex flex-wrap items-center gap-2"
                @submit.prevent="applyFilters"
              >
                <UInput
                  v-model="filterAction"
                  :placeholder="t('audit.filterAction')"
                  icon="i-lucide-filter"
                  class="min-w-48 flex-1 font-mono sm:max-w-xs"
                />
                <UInput
                  v-model="filterResourceType"
                  :placeholder="t('audit.filterResource')"
                  class="min-w-44 flex-1 font-mono sm:max-w-52"
                />
                <UInput
                  v-model="filterActor"
                  :placeholder="t('audit.filterActor')"
                  class="min-w-36 flex-1 font-mono sm:max-w-44"
                />
                <UButton
                  type="submit"
                  size="sm"
                  variant="outline"
                  color="neutral"
                  icon="i-lucide-search"
                >
                  {{ t("common.search") }}
                </UButton>
                <UButton
                  v-if="hasActiveFilters"
                  type="button"
                  size="sm"
                  variant="ghost"
                  color="neutral"
                  icon="i-lucide-x"
                  @click="clearFilters"
                >
                  {{ t("common.clear") }}
                </UButton>
              </form>

              <UCard :ui="{ body: 'p-0' }">
                <TableSkeleton
                  v-if="loadingEvents && events.length === 0"
                  :rows="6"
                  :columns="6"
                />

                <UEmpty
                  v-else-if="events.length === 0"
                  variant="naked"
                  icon="i-lucide-scroll-text"
                  :title="t('common.noData')"
                  class="py-12"
                />

                <UTable v-else :data="events" :columns="eventColumns">
                  <template #timestamp-cell="{ row }">
                    <span
                      class="whitespace-nowrap font-mono text-xs text-muted tabular-nums"
                    >
                      {{ formatDateTime(row.original.timestamp, locale) }}
                    </span>
                  </template>

                  <template #actorName-cell="{ row }">
                    <span class="font-mono text-xs text-highlighted">
                      {{ row.original.actorName ?? t("audit.actorSystem") }}
                    </span>
                  </template>

                  <template #action-cell="{ row }">
                    <span
                      class="whitespace-nowrap rounded bg-accented px-1.5 py-0.5 font-mono text-xs text-primary"
                    >
                      {{ row.original.action }}
                    </span>
                  </template>

                  <template #resourceId-cell="{ row }">
                    <div
                      class="max-w-52 truncate font-mono text-xs"
                      :title="`${row.original.resourceType}/${row.original.resourceId}`"
                    >
                      <span class="text-muted">
                        {{ row.original.resourceType }}/
                      </span>
                      <span class="text-highlighted">
                        {{ row.original.resourceId }}
                      </span>
                    </div>
                  </template>

                  <template #sourceIp-cell="{ row }">
                    <span class="font-mono text-xs text-muted tabular-nums">
                      {{ row.original.sourceIp ?? "—" }}
                    </span>
                  </template>

                  <template #entryHashSha512-cell="{ row }">
                    <div
                      v-if="row.original.entryHashSha512"
                      class="inline-flex items-center gap-1"
                    >
                      <span class="font-mono text-xs text-muted">
                        {{ row.original.entryHashSha512.slice(0, 10) }}…
                      </span>
                      <UButton
                        size="xs"
                        variant="ghost"
                        color="neutral"
                        icon="i-lucide-copy"
                        :aria-label="t('common.copy')"
                        @click="copyHash(row.original.entryHashSha512)"
                      />
                    </div>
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

            <div v-else key="checkpoints" class="space-y-4">
              <UCard :ui="{ body: 'p-0' }">
                <TableSkeleton
                  v-if="loadingCheckpoints && checkpoints.length === 0"
                  :rows="4"
                  :columns="5"
                />

                <UEmpty
                  v-else-if="checkpoints.length === 0"
                  variant="naked"
                  icon="i-lucide-shield-check"
                  :title="t('audit.noCheckpoints')"
                  class="py-12"
                />

                <UTable v-else :data="checkpoints" :columns="checkpointColumns">
                  <template #createdAt-cell="{ row }">
                    <span
                      class="whitespace-nowrap font-mono text-xs text-muted tabular-nums"
                    >
                      {{ formatDateTime(row.original.createdAt, locale) }}
                    </span>
                  </template>

                  <template #algorithm-cell="{ row }">
                    <StatusDot
                      :tone="
                        row.original.algorithm.startsWith('ML-DSA')
                          ? 'success'
                          : 'primary'
                      "
                      mono
                      :label="row.original.algorithm"
                    />
                  </template>

                  <template #signingKeyId-cell="{ row }">
                    <span class="font-mono text-xs text-highlighted">
                      {{ row.original.signingKeyId }}
                    </span>
                  </template>

                  <template #eventCount-cell="{ row }">
                    <span
                      class="font-mono text-xs text-highlighted tabular-nums"
                    >
                      {{ formatNumber(row.original.eventCount, locale) }}
                    </span>
                  </template>

                  <template #headHashSha512-cell="{ row }">
                    <div class="inline-flex items-center gap-1">
                      <span class="font-mono text-xs text-muted">
                        {{ row.original.headHashSha512.slice(0, 12) }}…
                      </span>
                      <UButton
                        size="xs"
                        variant="ghost"
                        color="neutral"
                        icon="i-lucide-copy"
                        :aria-label="t('common.copy')"
                        @click="copyHash(row.original.headHashSha512)"
                      />
                    </div>
                  </template>
                </UTable>
              </UCard>
            </div>
          </Transition>
        </div>
      </template>
    </UDashboardPanel>
  </div>
</template>
