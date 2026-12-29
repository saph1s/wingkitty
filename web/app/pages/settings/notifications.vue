<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import { apiClient, formatApiError, formatDateTime } from "~/api/client";
import type { components } from "~/api/schema";

type ProviderDescriptor =
  components["schemas"]["NotificationProviderDescriptor"];
type RuleDto = components["schemas"]["NotificationRuleDto"];
type DeliveryDto = components["schemas"]["NotificationDeliveryDto"];
type FeedSummary = components["schemas"]["FeedSummaryDto"];

const { t, locale } = useI18n();
const toast = useToast();

useHead(() => ({
  title: t("notifications.title"),
}));

const providers = ref<ProviderDescriptor[]>([]);
const eventTypes = ref<string[]>([]);
const rules = ref<RuleDto[]>([]);
const feeds = ref<FeedSummary[]>([]);
const loading = ref(true);
const errorMsg = ref<string | null>(null);

const editorOpen = ref(false);
const editingId = ref<string | null>(null);
const editingOriginalConfig = ref<Record<string, string> | null>(null);
const saving = ref(false);
const editorError = ref<string | null>(null);

const ruleForm = reactive({
  name: "",
  provider: "webhook",
  feedId: "__all__",
  enabled: true,
  allEvents: true,
  subscribedEvents: [] as string[],
  config: {} as Record<string, string>,
});

const testingId = ref<string | null>(null);
const deleteTarget = ref<RuleDto | null>(null);
const deleting = ref(false);

const deliveriesOpen = ref(false);
const deliveriesRule = ref<RuleDto | null>(null);
const deliveries = ref<DeliveryDto[]>([]);
const loadingDeliveries = ref(false);

const selectedProvider = computed(
  () =>
    providers.value.find((p) => p.providerKey === ruleForm.provider) ?? null,
);

const providerSelectItems = computed(() =>
  providers.value.map((p) => ({
    label: p.displayName,
    value: p.providerKey,
  })),
);

const feedSelectItems = computed(() => [
  { label: t("notifications.allFeeds"), value: "__all__" },
  ...feeds.value.map((f) => ({
    label: `${f.displayName} (${f.slug})`,
    value: f.id,
  })),
]);

const ruleColumns = computed<TableColumn<RuleDto>[]>(() => [
  { accessorKey: "name", header: t("notifications.colName") },
  { accessorKey: "provider", header: t("notifications.colProvider") },
  { accessorKey: "feedSlug", header: t("notifications.colScope") },
  { accessorKey: "enabled", header: t("common.status") },
  {
    id: "actions",
    header: "",
    meta: { class: { th: "text-right", td: "text-right" } },
  },
]);

watch(
  () => ruleForm.provider,
  (nextProvider) => {
    if (editingId.value) return;
    ruleForm.config = nextProvider === "smtp" ? { useTls: "true" } : {};
  },
);

function formatEventsSummary(evts: string[]): {
  label: string;
  extra: number;
  full: string;
} {
  if (evts.length === 0 || evts.includes("*")) {
    return {
      label: t("notifications.allEvents"),
      extra: 0,
      full: t("notifications.allEvents"),
    };
  }
  const visible = evts.slice(0, 2).join(", ");
  return {
    label: visible,
    extra: Math.max(0, evts.length - 2),
    full: evts.join(", "),
  };
}

function getBooleanConfig(fieldName: string, defaultValue = true): boolean {
  const val = ruleForm.config[fieldName];
  if (val === undefined || val === "") return defaultValue;
  return val.toLowerCase() !== "false";
}

function setBooleanConfig(fieldName: string, value: boolean) {
  ruleForm.config[fieldName] = value ? "true" : "false";
}

async function loadAll() {
  loading.value = true;
  errorMsg.value = null;
  try {
    const [provRes, rulesRes, feedsRes] = await Promise.all([
      apiClient.GET("/api/v1/notifications/providers"),
      apiClient.GET("/api/v1/notifications/rules"),
      apiClient.GET("/api/v1/feeds"),
    ]);

    if (provRes.error || rulesRes.error) {
      errorMsg.value = formatApiError(provRes.error ?? rulesRes.error);
      return;
    }

    providers.value = provRes.data?.providers ?? [];
    eventTypes.value = provRes.data?.eventTypes ?? [];
    rules.value = rulesRes.data ?? [];
    feeds.value = feedsRes.data ?? [];
  } finally {
    loading.value = false;
  }
}

function openCreate() {
  editingId.value = null;
  editingOriginalConfig.value = null;
  editorError.value = null;
  ruleForm.name = "";
  ruleForm.provider = providers.value[0]?.providerKey ?? "webhook";
  ruleForm.feedId = "__all__";
  ruleForm.enabled = true;
  ruleForm.allEvents = true;
  ruleForm.subscribedEvents = [...eventTypes.value];
  ruleForm.config = ruleForm.provider === "smtp" ? { useTls: "true" } : {};
  editorOpen.value = true;
}

function openEdit(rule: RuleDto) {
  editingId.value = rule.id;
  editingOriginalConfig.value = { ...rule.config };
  editorError.value = null;
  ruleForm.name = rule.name;
  ruleForm.provider = rule.provider;
  ruleForm.feedId = rule.feedId ?? "__all__";
  ruleForm.enabled = rule.enabled;
  const isAll =
    rule.subscribedEvents.length === 0 || rule.subscribedEvents.includes("*");
  ruleForm.allEvents = isAll;
  ruleForm.subscribedEvents = isAll
    ? [...eventTypes.value]
    : [...rule.subscribedEvents];
  ruleForm.config = { ...rule.config };
  editorOpen.value = true;
}

function clearMaskedSecretsIfDestinationChanged() {
  if (
    !editingId.value ||
    !editingOriginalConfig.value ||
    !selectedProvider.value
  ) {
    return;
  }
  const orig = editingOriginalConfig.value;
  let destinationChanged = false;
  if (ruleForm.provider === "webhook") {
    destinationChanged =
      (ruleForm.config.url ?? "").trim().toLowerCase() !==
      (orig.url ?? "").trim().toLowerCase();
  } else if (ruleForm.provider === "smtp") {
    const origTls = (orig.useTls ?? "true").toLowerCase() !== "false";
    const nextTls =
      (ruleForm.config.useTls ?? "true").toLowerCase() !== "false";
    destinationChanged =
      (ruleForm.config.host ?? "").trim().toLowerCase() !==
        (orig.host ?? "").trim().toLowerCase() ||
      (ruleForm.config.port ?? "587").trim() !== (orig.port ?? "587").trim() ||
      (origTls && !nextTls);
  }
  if (!destinationChanged) return;
  for (const field of selectedProvider.value.fields) {
    if (field.isSecret && ruleForm.config[field.name] === "••••••••") {
      ruleForm.config[field.name] = "";
    }
  }
}

watch(
  () => [
    ruleForm.config.url,
    ruleForm.config.host,
    ruleForm.config.port,
    ruleForm.config.useTls,
  ],
  () => {
    clearMaskedSecretsIfDestinationChanged();
  },
);

function toggleEvent(evt: string, checked: boolean) {
  const idx = ruleForm.subscribedEvents.indexOf(evt);
  if (checked && idx < 0) ruleForm.subscribedEvents.push(evt);
  else if (!checked && idx >= 0) ruleForm.subscribedEvents.splice(idx, 1);
}

async function handleSave() {
  if (!ruleForm.allEvents && ruleForm.subscribedEvents.length === 0) {
    editorError.value = t("notifications.selectAtLeastOneEvent");
    return;
  }

  saving.value = true;
  editorError.value = null;
  try {
    const body = {
      name: ruleForm.name.trim(),
      provider: ruleForm.provider,
      config: ruleForm.config,
      subscribedEvents: ruleForm.allEvents
        ? ["*"]
        : [...ruleForm.subscribedEvents],
      feedId: ruleForm.feedId === "__all__" ? null : ruleForm.feedId || null,
      enabled: ruleForm.enabled,
    };

    const res = editingId.value
      ? await apiClient.PUT("/api/v1/notifications/rules/{ruleId}", {
          params: { path: { ruleId: editingId.value } },
          body,
        })
      : await apiClient.POST("/api/v1/notifications/rules", { body });

    if (res.error) {
      editorError.value = formatApiError(res.error);
      return;
    }

    editorOpen.value = false;
    toast.add({
      title: t("notifications.savedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadAll();
  } finally {
    saving.value = false;
  }
}

async function handleTest(rule: RuleDto) {
  testingId.value = rule.id;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/notifications/rules/{ruleId}/test",
      { params: { path: { ruleId: rule.id } } },
    );
    if (error || !data) {
      toast.add({
        title: formatApiError(error),
        icon: "i-lucide-circle-alert",
        color: "error",
      });
      return;
    }
    toast.add({
      title: data.succeeded
        ? t("notifications.testSuccess")
        : t("notifications.testFailed"),
      description: data.errorMessage ?? undefined,
      icon: data.succeeded ? "i-lucide-check" : "i-lucide-circle-alert",
      color: data.succeeded ? "success" : "error",
    });
  } finally {
    testingId.value = null;
  }
}

async function openDeliveries(rule: RuleDto) {
  deliveriesRule.value = rule;
  deliveriesOpen.value = true;
  loadingDeliveries.value = true;
  deliveries.value = [];
  try {
    const { data } = await apiClient.GET(
      "/api/v1/notifications/rules/{ruleId}/deliveries",
      { params: { path: { ruleId: rule.id } } },
    );
    deliveries.value = data ?? [];
  } finally {
    loadingDeliveries.value = false;
  }
}

async function confirmDelete() {
  if (!deleteTarget.value) return;
  deleting.value = true;
  try {
    const { error } = await apiClient.DELETE(
      "/api/v1/notifications/rules/{ruleId}",
      { params: { path: { ruleId: deleteTarget.value.id } } },
    );
    if (error) {
      errorMsg.value = formatApiError(error);
      return;
    }
    deleteTarget.value = null;
    toast.add({
      title: t("notifications.deletedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadAll();
  } finally {
    deleting.value = false;
  }
}

onMounted(() => {
  void loadAll();
});
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="notifications">
      <template #header>
        <UDashboardNavbar :title="t('notifications.title')">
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
              @click="loadAll"
            />
            <UButton size="sm" icon="i-lucide-plus" @click="openCreate">
              {{ t("notifications.createRule") }}
            </UButton>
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

          <UCard :ui="{ body: 'p-0' }">
            <TableSkeleton
              v-if="loading && rules.length === 0"
              :rows="4"
              :columns="5"
            />

            <UEmpty
              v-else-if="rules.length === 0"
              variant="naked"
              icon="i-lucide-bell"
              :title="t('notifications.emptyTitle')"
              :description="t('notifications.emptyDesc')"
              :actions="[
                {
                  label: t('notifications.createRule'),
                  icon: 'i-lucide-plus',
                  onClick: openCreate,
                },
              ]"
              class="py-12"
            />

            <UTable v-else :data="rules" :columns="ruleColumns">
              <template #name-cell="{ row }">
                <div class="max-w-sm min-w-0">
                  <div class="truncate font-medium text-highlighted">
                    {{ row.original.name }}
                  </div>
                  <div
                    class="mt-0.5 flex items-center gap-1.5 font-mono text-xs text-muted"
                    :title="
                      formatEventsSummary(row.original.subscribedEvents).full
                    "
                  >
                    <span class="truncate">
                      {{
                        formatEventsSummary(row.original.subscribedEvents).label
                      }}
                    </span>
                    <span
                      v-if="
                        formatEventsSummary(row.original.subscribedEvents)
                          .extra > 0
                      "
                      class="shrink-0 rounded bg-accented px-1.5 py-0.5 text-toned tabular-nums"
                    >
                      +{{
                        formatEventsSummary(row.original.subscribedEvents).extra
                      }}
                    </span>
                  </div>
                </div>
              </template>

              <template #provider-cell="{ row }">
                <span
                  class="rounded bg-accented px-2 py-0.5 font-mono text-xs text-toned"
                >
                  {{ row.original.provider }}
                </span>
              </template>

              <template #feedSlug-cell="{ row }">
                <span class="font-mono text-xs text-muted">
                  {{ row.original.feedSlug ?? t("notifications.allFeeds") }}
                </span>
              </template>

              <template #enabled-cell="{ row }">
                <StatusDot
                  :tone="row.original.enabled ? 'success' : 'neutral'"
                  :label="
                    row.original.enabled
                      ? t('common.enabled')
                      : t('common.disabled')
                  "
                />
              </template>

              <template #actions-cell="{ row }">
                <div class="inline-flex items-center justify-end gap-1">
                  <UButton
                    size="xs"
                    variant="soft"
                    color="neutral"
                    icon="i-lucide-send"
                    :loading="testingId === row.original.id"
                    @click="handleTest(row.original)"
                  >
                    {{ t("notifications.sendTest") }}
                  </UButton>
                  <UButton
                    size="xs"
                    variant="ghost"
                    color="neutral"
                    icon="i-lucide-history"
                    :aria-label="t('notifications.deliveries')"
                    @click="openDeliveries(row.original)"
                  />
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
        </div>

        <!-- Create / Edit Rule Modal -->
        <UModal
          v-model:open="editorOpen"
          :title="
            editingId
              ? t('notifications.editRule')
              : t('notifications.createRule')
          "
          :ui="{ content: 'sm:max-w-xl' }"
        >
          <template #body>
            <form
              id="notif-rule-form"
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
                <UFormField :label="t('notifications.colName')" required>
                  <UInput v-model="ruleForm.name" required class="w-full" />
                </UFormField>

                <UFormField :label="t('notifications.colProvider')" required>
                  <USelect
                    v-model="ruleForm.provider"
                    :items="providerSelectItems"
                    value-key="value"
                    :disabled="Boolean(editingId)"
                    class="w-full"
                  />
                </UFormField>
              </div>

              <p v-if="selectedProvider" class="text-xs text-muted">
                {{ selectedProvider.description }}
              </p>

              <div class="grid gap-4 sm:grid-cols-2">
                <UFormField :label="t('notifications.colScope')">
                  <USelect
                    v-model="ruleForm.feedId"
                    :items="feedSelectItems"
                    value-key="value"
                    class="w-full"
                  />
                </UFormField>

                <div class="flex items-end pb-1.5">
                  <USwitch
                    v-model="ruleForm.enabled"
                    :label="t('common.enabled')"
                  />
                </div>
              </div>

              <div
                v-if="selectedProvider"
                class="space-y-3 rounded-lg border border-default bg-muted/40 p-4"
              >
                <template
                  v-for="field in selectedProvider.fields"
                  :key="field.name"
                >
                  <USwitch
                    v-if="field.type === 'boolean'"
                    :model-value="getBooleanConfig(field.name, true)"
                    :label="field.label"
                    @update:model-value="
                      (val) => setBooleanConfig(field.name, Boolean(val))
                    "
                  />
                  <UFormField
                    v-else
                    :label="field.label"
                    :required="field.required"
                  >
                    <UInput
                      v-model="ruleForm.config[field.name]"
                      :type="field.isSecret ? 'password' : 'text'"
                      :placeholder="field.placeholder ?? undefined"
                      :required="field.required && !editingId"
                      class="w-full font-mono"
                    />
                  </UFormField>
                </template>
              </div>

              <div class="space-y-3">
                <div class="flex items-center justify-between gap-2">
                  <span class="text-xs font-medium text-muted">
                    {{ t("notifications.subscribedEvents") }}
                  </span>
                  <USwitch
                    v-model="ruleForm.allEvents"
                    size="sm"
                    :label="t('notifications.allEvents')"
                  />
                </div>

                <div
                  v-if="!ruleForm.allEvents"
                  class="grid gap-2 rounded-lg border border-default bg-muted/40 p-3 sm:grid-cols-2"
                >
                  <UCheckbox
                    v-for="evt in eventTypes"
                    :key="evt"
                    :model-value="ruleForm.subscribedEvents.includes(evt)"
                    :label="evt"
                    :ui="{ label: 'font-mono text-xs' }"
                    @update:model-value="
                      (val) => toggleEvent(evt, Boolean(val))
                    "
                  />
                </div>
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
            <UButton type="submit" form="notif-rule-form" :loading="saving">
              {{ t("common.save") }}
            </UButton>
          </template>
        </UModal>

        <!-- Deliveries History Modal -->
        <UModal
          v-model:open="deliveriesOpen"
          :title="`${t('notifications.deliveries')} · ${deliveriesRule?.name ?? ''}`"
          :ui="{ content: 'sm:max-w-2xl' }"
        >
          <template #body>
            <div v-if="loadingDeliveries" class="space-y-2" aria-busy="true">
              <USkeleton v-for="i in 4" :key="i" class="h-12 w-full" />
            </div>

            <UEmpty
              v-else-if="deliveries.length === 0"
              variant="naked"
              icon="i-lucide-history"
              :title="t('common.noData')"
              class="py-8"
            />

            <div v-else class="max-h-96 space-y-2 overflow-auto">
              <div
                v-for="d in deliveries"
                :key="d.id"
                class="rounded-lg border border-default bg-muted/40 p-3 text-xs"
              >
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <div class="flex items-center gap-2">
                    <StatusDot
                      :tone="d.succeeded ? 'success' : 'error'"
                      mono
                      :label="
                        d.httpStatusCode
                          ? `HTTP ${d.httpStatusCode}`
                          : d.succeeded
                            ? 'OK'
                            : 'FAIL'
                      "
                    />
                    <span class="font-mono text-highlighted">
                      {{ d.eventType }}
                    </span>
                  </div>
                  <span class="font-mono text-muted tabular-nums">
                    {{ formatDateTime(d.attemptedAt, locale) }}
                  </span>
                </div>
                <p v-if="d.errorMessage" class="mt-1.5 font-mono text-error">
                  {{ d.errorMessage }}
                </p>
              </div>
            </div>
          </template>

          <template #footer>
            <UButton
              variant="soft"
              color="neutral"
              @click="deliveriesOpen = false"
            >
              {{ t("common.close") }}
            </UButton>
          </template>
        </UModal>

        <ConfirmModal
          :open="Boolean(deleteTarget)"
          :title="t('notifications.deleteConfirmTitle')"
          :description="
            t('notifications.deleteConfirmDesc', {
              name: deleteTarget?.name ?? '',
            })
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
      </template>
    </UDashboardPanel>
  </div>
</template>
