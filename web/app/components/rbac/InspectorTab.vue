<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import { apiClient, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";

type UserDto = components["schemas"]["UserDto"];
type FeedSummary = components["schemas"]["FeedSummaryDto"];
type EffectivePermissions = components["schemas"]["EffectivePermissionsResult"];
type PermissionGrantSource = components["schemas"]["PermissionGrantSource"];

const ALL_FEEDS_SENTINEL = "__all__";

const props = defineProps<{
  users: UserDto[];
  feeds: FeedSummary[];
}>();

const { t } = useI18n();

const inspectUserId = ref<string | undefined>(props.users[0]?.id);
const inspectFeedId = ref<string>(ALL_FEEDS_SENTINEL);
const inspectPackageId = ref("");
const inspectResult = ref<EffectivePermissions | null>(null);
const inspecting = ref(false);
const inspectError = ref<string | null>(null);

watch(
  () => props.users,
  (list) => {
    if (!inspectUserId.value && list.length > 0) {
      inspectUserId.value = list[0]!.id;
    }
  },
  { immediate: true },
);

const userItems = computed(() =>
  props.users.map((u) => ({
    label: `${u.username}${u.displayName ? ` (${u.displayName})` : ""}`,
    value: u.id,
  })),
);

const feedItems = computed(() => [
  { label: t("common.allFeeds"), value: ALL_FEEDS_SENTINEL },
  ...props.feeds.map((f) => ({
    label: `${f.displayName} (${f.slug})`,
    value: f.id,
  })),
]);

const grantColumns = computed<TableColumn<PermissionGrantSource>[]>(() => [
  { accessorKey: "roleName", header: t("rbac.colRole") },
  { accessorKey: "subjectName", header: t("rbac.colSubject") },
  { accessorKey: "scopeType", header: t("rbac.colScope") },
  {
    accessorKey: "permissions",
    header: t("rbac.effectivePermissions"),
    meta: { class: { td: "whitespace-normal" } },
  },
]);

async function runInspector() {
  if (!inspectUserId.value) return;
  inspecting.value = true;
  inspectError.value = null;
  try {
    const feedId =
      inspectFeedId.value === ALL_FEEDS_SENTINEL
        ? undefined
        : inspectFeedId.value;

    const { data, error } = await apiClient.GET(
      "/api/v1/rbac/effective-permissions",
      {
        params: {
          query: {
            userId: inspectUserId.value,
            feedId,
            packageIdentifier: inspectPackageId.value.trim() || undefined,
          },
        },
      },
    );
    if (error || !data) {
      inspectError.value = formatApiError(error);
      return;
    }
    inspectResult.value = data;
  } finally {
    inspecting.value = false;
  }
}
</script>

<template>
  <div class="space-y-4">
    <UCard>
      <form class="grid gap-4 md:grid-cols-4" @submit.prevent="runInspector">
        <UFormField :label="t('rbac.inspectorUser')" required>
          <USelect
            v-model="inspectUserId"
            :items="userItems"
            value-key="value"
            :placeholder="t('common.selectOption')"
            class="w-full"
          />
        </UFormField>

        <UFormField :label="t('rbac.inspectorFeed')">
          <USelect
            v-model="inspectFeedId"
            :items="feedItems"
            value-key="value"
            class="w-full"
          />
        </UFormField>

        <UFormField :label="t('rbac.inspectorPackage')">
          <UInput
            v-model="inspectPackageId"
            placeholder="Contoso.App"
            class="w-full font-mono"
          />
        </UFormField>

        <div class="flex items-end">
          <UButton
            type="submit"
            block
            :loading="inspecting"
            :disabled="!inspectUserId"
            icon="i-lucide-search-check"
          >
            {{ t("rbac.runInspect") }}
          </UButton>
        </div>
      </form>
    </UCard>

    <UAlert
      v-if="inspectError"
      color="error"
      variant="subtle"
      icon="i-lucide-circle-alert"
      :description="inspectError"
    />

    <div v-if="inspecting" class="space-y-4" aria-busy="true">
      <UCard>
        <div class="space-y-4">
          <div class="flex items-center justify-between gap-2">
            <div class="flex items-center gap-3">
              <USkeleton class="h-4 w-28" />
              <USkeleton class="h-3.5 w-16" />
            </div>
            <USkeleton class="h-3.5 w-24" />
          </div>
          <div class="flex flex-wrap gap-1.5">
            <USkeleton v-for="i in 6" :key="i" class="h-6 w-32 rounded" />
          </div>
        </div>
      </UCard>

      <UCard :title="t('rbac.matchedBindings')" :ui="{ body: 'p-0' }">
        <TableSkeleton :rows="3" :columns="4" :two-line-first="false" />
      </UCard>
    </div>

    <template v-else-if="inspectResult">
      <UCard>
        <div class="space-y-4">
          <div class="flex items-center justify-between gap-2">
            <div class="flex items-center gap-2.5">
              <span class="text-sm font-medium text-highlighted">
                {{ inspectResult.username }}
              </span>
              <StatusDot
                :tone="inspectResult.isActive ? 'success' : 'error'"
                :label="
                  inspectResult.isActive
                    ? t('common.active')
                    : t('common.inactive')
                "
              />
            </div>
            <span class="font-mono text-xs text-muted tabular-nums">
              {{
                t("rbac.permissionsCount", {
                  count: inspectResult.effectivePermissions.length,
                })
              }}
            </span>
          </div>

          <div class="flex flex-wrap gap-1.5">
            <code
              v-for="p in inspectResult.effectivePermissions"
              :key="p"
              class="rounded bg-muted px-2 py-0.5 font-mono text-xs text-success ring-1 ring-inset ring-default"
            >
              {{ p }}
            </code>
            <span
              v-if="inspectResult.effectivePermissions.length === 0"
              class="text-xs text-muted"
            >
              {{ t("common.noData") }}
            </span>
          </div>
        </div>
      </UCard>

      <UCard :title="t('rbac.matchedBindings')" :ui="{ body: 'p-0' }">
        <UEmpty
          v-if="inspectResult.matchedBindings.length === 0"
          variant="naked"
          icon="i-lucide-link"
          :title="t('common.noData')"
          class="py-8"
        />

        <UTable
          v-else
          :data="inspectResult.matchedBindings"
          :columns="grantColumns"
        >
          <template #roleName-cell="{ row }">
            <span class="font-medium text-highlighted">
              {{ row.original.roleName }}
            </span>
          </template>

          <template #subjectName-cell="{ row }">
            <span class="text-xs text-muted">
              {{
                t("rbac.viaSubject", {
                  type: row.original.subjectType,
                  name: row.original.subjectName,
                })
              }}
            </span>
          </template>

          <template #scopeType-cell="{ row }">
            <span class="font-mono text-xs text-muted">
              {{ row.original.scopeType }}
              <span v-if="row.original.feedSlug" class="text-default">
                · {{ row.original.feedSlug }}
              </span>
              <span v-if="row.original.packagePrefix" class="text-primary">
                / {{ row.original.packagePrefix }}
              </span>
            </span>
          </template>

          <template #permissions-cell="{ row }">
            <span class="font-mono text-xs text-muted">
              {{ row.original.permissions.join(", ") }}
            </span>
          </template>
        </UTable>
      </UCard>
    </template>
  </div>
</template>
