<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import { apiClient, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";

type UserDto = components["schemas"]["UserDto"];

const props = withDefaults(
  defineProps<{
    users: UserDto[];
    canManage?: boolean;
  }>(),
  { canManage: true },
);

const emit = defineEmits<{
  changed: [];
}>();

const { t } = useI18n();
const toast = useToast();

const userModalOpen = ref(false);
const saving = ref(false);
const modalError = ref<string | null>(null);
const togglingUserId = ref<string | null>(null);

const userForm = reactive({
  username: "",
  password: "",
  email: "",
  displayName: "",
});

const columns = computed<TableColumn<UserDto>[]>(() => [
  { accessorKey: "username", header: t("rbac.colUser") },
  { accessorKey: "identitySource", header: t("rbac.colSource") },
  { accessorKey: "groups", header: t("rbac.colGroups") },
  { accessorKey: "isActive", header: t("common.status") },
  {
    id: "actions",
    header: "",
    meta: { class: { th: "text-right", td: "text-right" } },
  },
]);

function openCreateUser() {
  modalError.value = null;
  userForm.username = "";
  userForm.password = "";
  userForm.email = "";
  userForm.displayName = "";
  userModalOpen.value = true;
}

defineExpose({ openCreate: openCreateUser });

async function createUser() {
  saving.value = true;
  modalError.value = null;
  try {
    const { error } = await apiClient.POST("/api/v1/rbac/users", {
      body: {
        username: userForm.username.trim(),
        password: userForm.password,
        email: userForm.email.trim() || null,
        displayName: userForm.displayName.trim() || null,
      },
    });
    if (error) {
      modalError.value = formatApiError(error);
      return;
    }
    userModalOpen.value = false;
    toast.add({
      title: t("rbac.userCreated"),
      icon: "i-lucide-check",
      color: "success",
    });
    emit("changed");
  } finally {
    saving.value = false;
  }
}

async function toggleUserActive(user: UserDto) {
  togglingUserId.value = user.id;
  try {
    const { error } = await apiClient.PATCH("/api/v1/rbac/users/{userId}", {
      params: { path: { userId: user.id } },
      body: {
        isActive: !user.isActive,
        email: null,
        displayName: null,
        newPassword: null,
      },
    });
    if (error) {
      toast.add({
        title: formatApiError(error),
        icon: "i-lucide-circle-alert",
        color: "error",
      });
      return;
    }
    toast.add({
      title: t("rbac.userUpdated"),
      icon: "i-lucide-check",
      color: "success",
    });
    emit("changed");
  } finally {
    togglingUserId.value = null;
  }
}
</script>

<template>
  <div class="space-y-4">
    <UCard :ui="{ body: 'p-0' }">
      <UEmpty
        v-if="users.length === 0"
        variant="naked"
        icon="i-lucide-user"
        :title="t('common.noData')"
        class="py-10"
      />

      <UTable v-else :data="users" :columns="columns">
        <template #username-cell="{ row }">
          <div>
            <div class="font-medium text-highlighted">
              {{ row.original.username }}
            </div>
            <div
              v-if="row.original.displayName || row.original.email"
              class="text-xs text-muted"
            >
              {{ row.original.displayName ?? "" }}
              <span v-if="row.original.displayName && row.original.email">
                ·
              </span>
              <span v-if="row.original.email">{{ row.original.email }}</span>
            </div>
          </div>
        </template>

        <template #identitySource-cell="{ row }">
          <span class="font-mono text-xs text-muted">
            {{ row.original.identitySource }}
          </span>
        </template>

        <template #groups-cell="{ row }">
          <span class="text-xs text-muted">
            {{
              row.original.groups.length > 0
                ? row.original.groups.join(", ")
                : "—"
            }}
          </span>
        </template>

        <template #isActive-cell="{ row }">
          <StatusDot
            :tone="row.original.isActive ? 'success' : 'error'"
            :label="
              row.original.isActive ? t('common.active') : t('common.inactive')
            "
          />
        </template>

        <template #actions-cell="{ row }">
          <UButton
            v-if="props.canManage"
            size="xs"
            variant="soft"
            :color="row.original.isActive ? 'warning' : 'success'"
            :loading="togglingUserId === row.original.id"
            @click="toggleUserActive(row.original)"
          >
            {{
              row.original.isActive ? t("rbac.deactivate") : t("rbac.activate")
            }}
          </UButton>
        </template>
      </UTable>
    </UCard>

    <UModal
      v-model:open="userModalOpen"
      :title="t('rbac.createUser')"
      :ui="{ content: 'sm:max-w-md' }"
    >
      <template #body>
        <form
          id="rbac-user-form"
          class="space-y-4"
          @submit.prevent="createUser"
        >
          <UAlert
            v-if="modalError"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="modalError"
          />
          <UFormField :label="t('auth.username')" required>
            <UInput
              v-model="userForm.username"
              required
              autofocus
              class="w-full"
            />
          </UFormField>
          <UFormField :label="t('auth.password')" required>
            <UInput
              v-model="userForm.password"
              type="password"
              autocomplete="new-password"
              required
              class="w-full"
            />
          </UFormField>
          <UFormField :label="t('auth.displayName')">
            <UInput v-model="userForm.displayName" class="w-full" />
          </UFormField>
          <UFormField :label="t('auth.email')">
            <UInput v-model="userForm.email" type="email" class="w-full" />
          </UFormField>
        </form>
      </template>

      <template #footer>
        <UButton
          variant="ghost"
          color="neutral"
          :disabled="saving"
          @click="userModalOpen = false"
        >
          {{ t("common.cancel") }}
        </UButton>
        <UButton type="submit" form="rbac-user-form" :loading="saving">
          {{ t("common.create") }}
        </UButton>
      </template>
    </UModal>
  </div>
</template>
