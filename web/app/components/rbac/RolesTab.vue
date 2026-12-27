<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import { apiClient, formatApiError, formatNumber } from "~/api/client";
import type { components } from "~/api/schema";

type PermissionItem = components["schemas"]["PermissionCatalogItem"];
type RoleDto = components["schemas"]["RoleDto"];

const props = withDefaults(
  defineProps<{
    roles: RoleDto[];
    permissionsCatalog: PermissionItem[];
    canManage?: boolean;
  }>(),
  { canManage: true },
);

const emit = defineEmits<{
  changed: [];
}>();

const { t, locale } = useI18n();
const toast = useToast();

const roleModalOpen = ref(false);
const editingRoleId = ref<string | null>(null);
const saving = ref(false);
const modalError = ref<string | null>(null);
const deleteTarget = ref<RoleDto | null>(null);
const deleting = ref(false);
const expandedRoles = ref<Record<string, boolean>>({});

const roleForm = reactive({
  name: "",
  description: "",
  permissions: [] as string[],
});

const systemPermissions = computed(() =>
  props.permissionsCatalog.filter((p) => p.category === "System"),
);
const feedPermissions = computed(() =>
  props.permissionsCatalog.filter((p) => p.category === "Feed"),
);

const columns = computed<TableColumn<RoleDto>[]>(() => [
  { accessorKey: "name", header: t("rbac.colRole") },
  {
    accessorKey: "permissions",
    header: t("rbac.effectivePermissions"),
    meta: { class: { td: "whitespace-normal" } },
  },
  {
    id: "count",
    header: "#",
    meta: { class: { th: "text-right w-16", td: "text-right w-16" } },
  },
  {
    id: "actions",
    header: "",
    meta: { class: { th: "text-right w-32", td: "text-right w-32" } },
  },
]);

function openCreateRole(cloneFrom?: RoleDto) {
  editingRoleId.value = null;
  modalError.value = null;
  roleForm.name = cloneFrom
    ? `${cloneFrom.name} (${t("rbac.cloneSuffix")})`
    : "";
  roleForm.description = cloneFrom?.description ?? "";
  roleForm.permissions = cloneFrom ? [...cloneFrom.permissions] : [];
  roleModalOpen.value = true;
}

defineExpose({ openCreate: () => openCreateRole() });

function openEditRole(role: RoleDto) {
  editingRoleId.value = role.id;
  modalError.value = null;
  roleForm.name = role.name;
  roleForm.description = role.description ?? "";
  roleForm.permissions = [...role.permissions];
  roleModalOpen.value = true;
}

function togglePermission(key: string) {
  const idx = roleForm.permissions.indexOf(key);
  if (idx >= 0) roleForm.permissions.splice(idx, 1);
  else roleForm.permissions.push(key);
}

function toggleExpanded(roleId: string) {
  expandedRoles.value[roleId] = !expandedRoles.value[roleId];
}

async function saveRole() {
  saving.value = true;
  modalError.value = null;
  try {
    const body = {
      name: roleForm.name.trim(),
      description: roleForm.description.trim() || null,
      permissions: [...roleForm.permissions],
    };

    const res = editingRoleId.value
      ? await apiClient.PUT("/api/v1/rbac/roles/{roleId}", {
          params: { path: { roleId: editingRoleId.value } },
          body,
        })
      : await apiClient.POST("/api/v1/rbac/roles", { body });

    if (res.error) {
      modalError.value = formatApiError(res.error);
      return;
    }

    roleModalOpen.value = false;
    toast.add({
      title: t("rbac.roleSaved"),
      icon: "i-lucide-check",
      color: "success",
    });
    emit("changed");
  } finally {
    saving.value = false;
  }
}

async function confirmDeleteRole() {
  if (!deleteTarget.value) return;
  deleting.value = true;
  try {
    const { error } = await apiClient.DELETE("/api/v1/rbac/roles/{roleId}", {
      params: { path: { roleId: deleteTarget.value.id } },
    });
    if (error) {
      toast.add({
        title: formatApiError(error),
        icon: "i-lucide-circle-alert",
        color: "error",
      });
      deleteTarget.value = null;
      return;
    }
    deleteTarget.value = null;
    toast.add({
      title: t("rbac.roleDeleted"),
      icon: "i-lucide-check",
      color: "success",
    });
    emit("changed");
  } finally {
    deleting.value = false;
  }
}
</script>

<template>
  <div class="space-y-4">
    <UCard :ui="{ body: 'p-0' }">
      <UEmpty
        v-if="roles.length === 0"
        variant="naked"
        icon="i-lucide-shield"
        :title="t('common.noData')"
        class="py-10"
      />

      <UTable v-else :data="roles" :columns="columns">
        <template #name-cell="{ row }">
          <div class="min-w-48 max-w-xs whitespace-normal">
            <div class="flex items-center gap-2">
              <span class="font-medium text-highlighted">
                {{ row.original.name }}
              </span>
              <span
                class="shrink-0 rounded bg-accented px-1.5 py-0.5 text-xs text-muted"
              >
                {{
                  row.original.isSystem
                    ? t("rbac.systemRole")
                    : t("rbac.customRole")
                }}
              </span>
            </div>
            <p
              v-if="row.original.description"
              class="mt-0.5 text-xs text-muted"
            >
              {{ row.original.description }}
            </p>
          </div>
        </template>

        <template #permissions-cell="{ row }">
          <div class="flex flex-wrap items-center gap-1.5">
            <code
              v-for="perm in expandedRoles[row.original.id]
                ? row.original.permissions
                : row.original.permissions.slice(0, 4)"
              :key="perm"
              class="rounded bg-muted px-2 py-0.5 font-mono text-xs text-toned ring-1 ring-inset ring-default"
            >
              {{ perm }}
            </code>
            <UButton
              v-if="row.original.permissions.length > 4"
              size="xs"
              variant="ghost"
              color="neutral"
              class="font-mono"
              @click="toggleExpanded(row.original.id)"
            >
              {{
                expandedRoles[row.original.id]
                  ? "−"
                  : `+${row.original.permissions.length - 4}`
              }}
            </UButton>
          </div>
        </template>

        <template #count-cell="{ row }">
          <span class="font-mono text-xs text-muted tabular-nums">
            {{ formatNumber(row.original.permissions.length, locale) }}
          </span>
        </template>

        <template #actions-cell="{ row }">
          <div
            v-if="props.canManage"
            class="inline-flex items-center justify-end gap-1"
          >
            <UButton
              size="xs"
              variant="ghost"
              color="neutral"
              icon="i-lucide-copy"
              :aria-label="t('common.clone')"
              @click="openCreateRole(row.original)"
            />
            <UButton
              v-if="!row.original.isSystem"
              size="xs"
              variant="ghost"
              color="neutral"
              icon="i-lucide-pencil"
              :aria-label="t('common.edit')"
              @click="openEditRole(row.original)"
            />
            <UButton
              v-if="!row.original.isSystem"
              size="xs"
              variant="ghost"
              color="error"
              icon="i-lucide-trash-2"
              :aria-label="t('common.delete')"
              @click="deleteTarget = row.original"
            />
          </div>
        </template>
      </UTable>
    </UCard>

    <UModal
      v-model:open="roleModalOpen"
      :title="editingRoleId ? t('rbac.editRole') : t('rbac.createRole')"
      :ui="{ content: 'sm:max-w-2xl' }"
    >
      <template #body>
        <form id="rbac-role-form" class="space-y-4" @submit.prevent="saveRole">
          <UAlert
            v-if="modalError"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="modalError"
          />

          <div class="grid gap-4 sm:grid-cols-2">
            <UFormField :label="t('common.name')" required>
              <UInput v-model="roleForm.name" required class="w-full" />
            </UFormField>
            <UFormField :label="t('common.description')">
              <UInput v-model="roleForm.description" class="w-full" />
            </UFormField>
          </div>

          <div class="grid gap-6 pt-1 sm:grid-cols-2">
            <div class="space-y-2.5">
              <div class="text-xs font-medium text-muted">
                {{ t("rbac.systemPermissions") }}
              </div>
              <UCheckbox
                v-for="perm in systemPermissions"
                :key="perm.key"
                :model-value="roleForm.permissions.includes(perm.key)"
                :label="perm.key"
                :description="perm.description"
                :ui="{ label: 'font-mono text-xs' }"
                @update:model-value="togglePermission(perm.key)"
              />
            </div>

            <div class="space-y-2.5">
              <div class="text-xs font-medium text-muted">
                {{ t("rbac.feedPermissions") }}
              </div>
              <UCheckbox
                v-for="perm in feedPermissions"
                :key="perm.key"
                :model-value="roleForm.permissions.includes(perm.key)"
                :label="perm.key"
                :description="perm.description"
                :ui="{ label: 'font-mono text-xs' }"
                @update:model-value="togglePermission(perm.key)"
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
          @click="roleModalOpen = false"
        >
          {{ t("common.cancel") }}
        </UButton>
        <UButton type="submit" form="rbac-role-form" :loading="saving">
          {{ t("common.save") }}
        </UButton>
      </template>
    </UModal>

    <ConfirmModal
      :open="Boolean(deleteTarget)"
      :title="t('rbac.deleteRoleTitle')"
      :description="
        t('rbac.deleteRoleDesc', { name: deleteTarget?.name ?? '' })
      "
      :confirm-label="t('common.delete')"
      :loading="deleting"
      @update:open="
        (val) => {
          if (!val) deleteTarget = null;
        }
      "
      @confirm="confirmDeleteRole"
    />
  </div>
</template>
