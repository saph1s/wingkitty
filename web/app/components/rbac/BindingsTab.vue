<script setup lang="ts">
import type { TableColumn } from "@nuxt/ui";
import { apiClient, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";

type RoleDto = components["schemas"]["RoleDto"];
type GroupDto = components["schemas"]["GroupDto"];
type UserDto = components["schemas"]["UserDto"];
type FeedSummary = components["schemas"]["FeedSummaryDto"];
type RoleBindingDto = components["schemas"]["RoleBindingDto"];
type RoleScopeType = components["schemas"]["RoleScopeType"];

const props = defineProps<{
  bindings: RoleBindingDto[];
  roles: RoleDto[];
  users: UserDto[];
  groups: GroupDto[];
  feeds: FeedSummary[];
}>();

const emit = defineEmits<{
  changed: [];
}>();

const { t } = useI18n();
const toast = useToast();

const bindingModalOpen = ref(false);
const saving = ref(false);
const modalError = ref<string | null>(null);
const deleteTarget = ref<RoleBindingDto | null>(null);
const deleting = ref(false);

const bindingForm = reactive({
  roleId: undefined as string | undefined,
  subjectType: "User" as "User" | "Group",
  userId: undefined as string | undefined,
  groupId: undefined as string | undefined,
  scopeType: "Global" as RoleScopeType,
  feedId: undefined as string | undefined,
  packagePrefix: "",
});

const scopeOptions: RoleScopeType[] = ["Global", "Feed", "PackagePrefix"];

const roleItems = computed(() =>
  props.roles.map((r) => ({ label: r.name, value: r.id })),
);
const userItems = computed(() =>
  props.users.map((u) => ({
    label: `${u.username}${u.displayName ? ` (${u.displayName})` : ""}`,
    value: u.id,
  })),
);
const groupItems = computed(() =>
  props.groups.map((g) => ({
    label: `${g.name} [${g.identitySource}]`,
    value: g.id,
  })),
);
const feedItems = computed(() =>
  props.feeds.map((f) => ({
    label: `${f.displayName} (${f.slug})`,
    value: f.id,
  })),
);

const columns = computed<TableColumn<RoleBindingDto>[]>(() => [
  { accessorKey: "roleName", header: t("rbac.colRole") },
  { id: "subject", header: t("rbac.colSubject") },
  { accessorKey: "scopeType", header: t("rbac.colScope") },
  {
    id: "actions",
    header: "",
    meta: { class: { th: "text-right", td: "text-right" } },
  },
]);

function openCreateBinding() {
  modalError.value = null;
  bindingForm.roleId = props.roles[0]?.id;
  bindingForm.subjectType = "User";
  bindingForm.userId = props.users[0]?.id;
  bindingForm.groupId = props.groups[0]?.id;
  bindingForm.scopeType = "Global";
  bindingForm.feedId = props.feeds[0]?.id;
  bindingForm.packagePrefix = "";
  bindingModalOpen.value = true;
}

defineExpose({ openCreate: openCreateBinding });

function bindingSubjectName(b: RoleBindingDto): string {
  return b.userId ? (b.username ?? "") : (b.groupName ?? "");
}

async function createBinding() {
  modalError.value = null;

  if (!bindingForm.roleId) {
    modalError.value = t("rbac.validationSelectRole");
    return;
  }
  if (bindingForm.subjectType === "User" && !bindingForm.userId) {
    modalError.value = t("rbac.validationSelectSubject");
    return;
  }
  if (bindingForm.subjectType === "Group" && !bindingForm.groupId) {
    modalError.value = t("rbac.validationSelectSubject");
    return;
  }
  if (bindingForm.scopeType !== "Global" && !bindingForm.feedId) {
    modalError.value = t("rbac.validationSelectFeed");
    return;
  }
  if (
    bindingForm.scopeType === "PackagePrefix" &&
    !bindingForm.packagePrefix.trim()
  ) {
    modalError.value = t("rbac.validationPackagePrefix");
    return;
  }

  saving.value = true;
  try {
    const { error } = await apiClient.POST("/api/v1/rbac/bindings", {
      body: {
        roleId: bindingForm.roleId,
        userId:
          bindingForm.subjectType === "User"
            ? (bindingForm.userId ?? null)
            : null,
        groupId:
          bindingForm.subjectType === "Group"
            ? (bindingForm.groupId ?? null)
            : null,
        scopeType: bindingForm.scopeType,
        feedId:
          bindingForm.scopeType === "Global"
            ? null
            : (bindingForm.feedId ?? null),
        packagePrefix:
          bindingForm.scopeType === "PackagePrefix"
            ? bindingForm.packagePrefix.trim()
            : null,
      },
    });
    if (error) {
      modalError.value = formatApiError(error);
      return;
    }
    bindingModalOpen.value = false;
    toast.add({
      title: t("rbac.bindingCreated"),
      icon: "i-lucide-check",
      color: "success",
    });
    emit("changed");
  } finally {
    saving.value = false;
  }
}

async function confirmDeleteBinding() {
  if (!deleteTarget.value) return;
  deleting.value = true;
  try {
    const { error } = await apiClient.DELETE(
      "/api/v1/rbac/bindings/{bindingId}",
      {
        params: { path: { bindingId: deleteTarget.value.id } },
      },
    );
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
      title: t("rbac.bindingDeleted"),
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
        v-if="bindings.length === 0"
        variant="naked"
        icon="i-lucide-link"
        :title="t('common.noData')"
        class="py-10"
      />

      <UTable v-else :data="bindings" :columns="columns">
        <template #roleName-cell="{ row }">
          <span class="font-medium text-highlighted">
            {{ row.original.roleName }}
          </span>
        </template>

        <template #subject-cell="{ row }">
          <div class="flex items-center gap-2">
            <UIcon
              :name="row.original.userId ? 'i-lucide-user' : 'i-lucide-users'"
              class="size-4 shrink-0 text-muted"
            />
            <span class="text-sm text-default">
              {{ bindingSubjectName(row.original) }}
            </span>
            <span class="text-xs text-dimmed">
              {{ row.original.userId ? t("rbac.user") : t("rbac.group") }}
            </span>
          </div>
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

        <template #actions-cell="{ row }">
          <UButton
            size="xs"
            color="error"
            variant="ghost"
            icon="i-lucide-trash-2"
            :aria-label="t('common.delete')"
            @click="deleteTarget = row.original"
          />
        </template>
      </UTable>
    </UCard>

    <UModal
      v-model:open="bindingModalOpen"
      :title="t('rbac.createBinding')"
      :ui="{ content: 'sm:max-w-md' }"
    >
      <template #body>
        <form
          id="rbac-binding-form"
          class="space-y-4"
          @submit.prevent="createBinding"
        >
          <UAlert
            v-if="modalError"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="modalError"
          />

          <UFormField :label="t('rbac.role')" required>
            <USelect
              v-model="bindingForm.roleId"
              :items="roleItems"
              value-key="value"
              :placeholder="t('common.selectOption')"
              class="w-full"
            />
          </UFormField>

          <UFormField :label="t('rbac.subjectType')">
            <USelect
              v-model="bindingForm.subjectType"
              :items="['User', 'Group']"
              class="w-full"
            />
          </UFormField>

          <UFormField
            v-if="bindingForm.subjectType === 'User'"
            :label="t('rbac.user')"
            required
          >
            <USelect
              v-model="bindingForm.userId"
              :items="userItems"
              value-key="value"
              :placeholder="t('common.selectOption')"
              class="w-full"
            />
          </UFormField>

          <UFormField v-else :label="t('rbac.group')" required>
            <USelect
              v-model="bindingForm.groupId"
              :items="groupItems"
              value-key="value"
              :placeholder="t('common.selectOption')"
              class="w-full"
            />
          </UFormField>

          <UFormField :label="t('rbac.scopeType')">
            <USelect
              v-model="bindingForm.scopeType"
              :items="scopeOptions"
              class="w-full"
            />
          </UFormField>

          <UFormField
            v-if="bindingForm.scopeType !== 'Global'"
            :label="t('rbac.feed')"
            required
          >
            <USelect
              v-model="bindingForm.feedId"
              :items="feedItems"
              value-key="value"
              :placeholder="t('common.selectOption')"
              class="w-full"
            />
          </UFormField>

          <UFormField
            v-if="bindingForm.scopeType === 'PackagePrefix'"
            :label="t('rbac.packagePrefix')"
            required
          >
            <UInput
              v-model="bindingForm.packagePrefix"
              placeholder="Contoso.*"
              class="w-full font-mono"
            />
          </UFormField>
        </form>
      </template>

      <template #footer>
        <UButton
          variant="ghost"
          color="neutral"
          :disabled="saving"
          @click="bindingModalOpen = false"
        >
          {{ t("common.cancel") }}
        </UButton>
        <UButton type="submit" form="rbac-binding-form" :loading="saving">
          {{ t("common.create") }}
        </UButton>
      </template>
    </UModal>

    <ConfirmModal
      :open="Boolean(deleteTarget)"
      :title="t('rbac.deleteBindingTitle')"
      :description="
        t('rbac.deleteBindingDesc', {
          role: deleteTarget?.roleName ?? '',
          subject: deleteTarget ? bindingSubjectName(deleteTarget) : '',
        })
      "
      :confirm-label="t('common.delete')"
      :loading="deleting"
      @update:open="
        (val) => {
          if (!val) deleteTarget = null;
        }
      "
      @confirm="confirmDeleteBinding"
    />
  </div>
</template>
