<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import { apiClient, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";

type GroupDto = components["schemas"]["GroupDto"];
type UserDto = components["schemas"]["UserDto"];

const props = withDefaults(
  defineProps<{
    groups: GroupDto[];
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

const groupModalOpen = ref(false);
const saving = ref(false);
const modalError = ref<string | null>(null);
const groupForm = reactive({ name: "", description: "" });

const addMemberGroup = ref<GroupDto | null>(null);
const addMemberUserId = ref<string | undefined>(undefined);
const addingMember = ref(false);
const addMemberError = ref<string | null>(null);

const deleteTarget = ref<GroupDto | null>(null);
const deleting = ref(false);

const userItems = computed(() =>
  props.users.map((u) => ({
    label: `${u.username}${u.displayName ? ` (${u.displayName})` : ""}`,
    value: u.id,
  })),
);

const columns = computed<TableColumn<GroupDto>[]>(() => [
  { accessorKey: "name", header: t("rbac.group") },
  { accessorKey: "identitySource", header: t("rbac.colSource") },
  {
    accessorKey: "members",
    header: t("rbac.members"),
    meta: { class: { td: "whitespace-normal" } },
  },
  {
    id: "actions",
    header: "",
    meta: { class: { th: "text-right w-36", td: "text-right w-36" } },
  },
]);

function openCreateGroup() {
  modalError.value = null;
  groupForm.name = "";
  groupForm.description = "";
  groupModalOpen.value = true;
}

defineExpose({ openCreate: openCreateGroup });

function openAddMember(group: GroupDto) {
  addMemberError.value = null;
  addMemberUserId.value = undefined;
  addMemberGroup.value = group;
}

async function createGroup() {
  saving.value = true;
  modalError.value = null;
  try {
    const { error } = await apiClient.POST("/api/v1/rbac/groups", {
      body: {
        name: groupForm.name.trim(),
        description: groupForm.description.trim() || null,
      },
    });
    if (error) {
      modalError.value = formatApiError(error);
      return;
    }
    groupModalOpen.value = false;
    toast.add({
      title: t("rbac.groupCreated"),
      icon: "i-lucide-check",
      color: "success",
    });
    emit("changed");
  } finally {
    saving.value = false;
  }
}

async function confirmDeleteGroup() {
  if (!deleteTarget.value) return;
  deleting.value = true;
  try {
    const { error } = await apiClient.DELETE("/api/v1/rbac/groups/{groupId}", {
      params: { path: { groupId: deleteTarget.value.id } },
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
      title: t("rbac.groupDeleted"),
      icon: "i-lucide-check",
      color: "success",
    });
    emit("changed");
  } finally {
    deleting.value = false;
  }
}

async function addMemberToGroup() {
  if (!addMemberGroup.value || !addMemberUserId.value) return;
  addingMember.value = true;
  addMemberError.value = null;
  try {
    const { error } = await apiClient.POST(
      "/api/v1/rbac/groups/{groupId}/members",
      {
        params: { path: { groupId: addMemberGroup.value.id } },
        body: { userId: addMemberUserId.value },
      },
    );
    if (error) {
      addMemberError.value = formatApiError(error);
      return;
    }
    addMemberGroup.value = null;
    addMemberUserId.value = undefined;
    toast.add({
      title: t("rbac.memberAdded"),
      icon: "i-lucide-check",
      color: "success",
    });
    emit("changed");
  } finally {
    addingMember.value = false;
  }
}

async function removeMember(groupId: string, userId: string) {
  const { error } = await apiClient.DELETE(
    "/api/v1/rbac/groups/{groupId}/members/{userId}",
    { params: { path: { groupId, userId } } },
  );
  if (error) {
    toast.add({
      title: formatApiError(error),
      icon: "i-lucide-circle-alert",
      color: "error",
    });
    return;
  }
  toast.add({
    title: t("rbac.memberRemoved"),
    icon: "i-lucide-check",
    color: "success",
  });
  emit("changed");
}
</script>

<template>
  <div class="space-y-4">
    <UCard :ui="{ body: 'p-0' }">
      <UEmpty
        v-if="groups.length === 0"
        variant="naked"
        icon="i-lucide-users"
        :title="t('common.noData')"
        class="py-10"
      />

      <UTable v-else :data="groups" :columns="columns">
        <template #name-cell="{ row }">
          <div class="min-w-44 max-w-xs whitespace-normal">
            <div class="font-medium text-highlighted">
              {{ row.original.name }}
            </div>
            <p
              v-if="row.original.description"
              class="mt-0.5 text-xs text-muted"
            >
              {{ row.original.description }}
            </p>
          </div>
        </template>

        <template #identitySource-cell="{ row }">
          <StatusDot
            :tone="
              row.original.identitySource === 'Local' ? 'neutral' : 'primary'
            "
            mono
            :label="
              row.original.identitySource === 'Local'
                ? row.original.identitySource
                : `${row.original.identitySource} · ${t('rbac.externalReadOnly')}`
            "
          />
        </template>

        <template #members-cell="{ row }">
          <div class="flex flex-wrap items-center gap-1.5">
            <span
              v-if="row.original.members.length === 0"
              class="text-xs text-muted"
            >
              {{ t("rbac.noMembers") }}
            </span>
            <span
              v-for="m in row.original.members"
              :key="m.userId"
              class="inline-flex items-center gap-1 rounded-md bg-muted px-2 py-0.5 font-mono text-xs text-default ring-1 ring-inset ring-default"
            >
              <span>{{ m.username }}</span>
              <UButton
                v-if="
                  props.canManage && row.original.identitySource === 'Local'
                "
                size="xs"
                variant="ghost"
                color="neutral"
                icon="i-lucide-x"
                :ui="{ base: 'p-0.5' }"
                :aria-label="t('common.delete')"
                @click="removeMember(row.original.id, m.userId)"
              />
            </span>
          </div>
        </template>

        <template #actions-cell="{ row }">
          <div
            v-if="props.canManage && row.original.identitySource === 'Local'"
            class="inline-flex items-center justify-end gap-1"
          >
            <UButton
              size="xs"
              variant="ghost"
              color="neutral"
              icon="i-lucide-user-plus"
              :aria-label="t('rbac.addMember')"
              @click="openAddMember(row.original)"
            />
            <UButton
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
      v-model:open="groupModalOpen"
      :title="t('rbac.createGroup')"
      :ui="{ content: 'sm:max-w-md' }"
    >
      <template #body>
        <form
          id="rbac-group-form"
          class="space-y-4"
          @submit.prevent="createGroup"
        >
          <UAlert
            v-if="modalError"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="modalError"
          />
          <UFormField :label="t('common.name')" required>
            <UInput
              v-model="groupForm.name"
              required
              autofocus
              class="w-full"
            />
          </UFormField>
          <UFormField :label="t('common.description')">
            <UInput v-model="groupForm.description" class="w-full" />
          </UFormField>
        </form>
      </template>

      <template #footer>
        <UButton
          variant="ghost"
          color="neutral"
          :disabled="saving"
          @click="groupModalOpen = false"
        >
          {{ t("common.cancel") }}
        </UButton>
        <UButton type="submit" form="rbac-group-form" :loading="saving">
          {{ t("common.create") }}
        </UButton>
      </template>
    </UModal>

    <UModal
      :open="Boolean(addMemberGroup)"
      :title="`${t('rbac.addMember')} · ${addMemberGroup?.name ?? ''}`"
      :ui="{ content: 'sm:max-w-md' }"
      @update:open="
        (val) => {
          if (!val) addMemberGroup = null;
        }
      "
    >
      <template #body>
        <form
          id="rbac-add-member-form"
          class="space-y-4"
          @submit.prevent="addMemberToGroup"
        >
          <UAlert
            v-if="addMemberError"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="addMemberError"
          />
          <UFormField :label="t('rbac.user')" required>
            <USelect
              v-model="addMemberUserId"
              :items="userItems"
              value-key="value"
              :placeholder="t('common.selectOption')"
              class="w-full"
            />
          </UFormField>
        </form>
      </template>

      <template #footer>
        <UButton
          variant="ghost"
          color="neutral"
          :disabled="addingMember"
          @click="addMemberGroup = null"
        >
          {{ t("common.cancel") }}
        </UButton>
        <UButton
          type="submit"
          form="rbac-add-member-form"
          :loading="addingMember"
          :disabled="!addMemberUserId"
        >
          {{ t("common.save") }}
        </UButton>
      </template>
    </UModal>

    <ConfirmModal
      :open="Boolean(deleteTarget)"
      :title="t('rbac.deleteGroupTitle')"
      :description="
        t('rbac.deleteGroupDesc', { name: deleteTarget?.name ?? '' })
      "
      :confirm-label="t('common.delete')"
      :loading="deleting"
      @update:open="
        (val) => {
          if (!val) deleteTarget = null;
        }
      "
      @confirm="confirmDeleteGroup"
    />
  </div>
</template>
