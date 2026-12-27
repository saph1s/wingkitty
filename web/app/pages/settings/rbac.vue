<script setup lang="ts">
import { apiClient, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type PermissionItem = components["schemas"]["PermissionCatalogItem"];
type RoleDto = components["schemas"]["RoleDto"];
type GroupDto = components["schemas"]["GroupDto"];
type UserDto = components["schemas"]["UserDto"];
type RoleBindingDto = components["schemas"]["RoleBindingDto"];
type FeedSummary = components["schemas"]["FeedSummaryDto"];

const { t } = useI18n();
const auth = useAuthStore();

useHead(() => ({
  title: t("rbac.title"),
}));

const activeTab = ref("roles");
const loading = ref(true);
const initialLoaded = ref(false);
const errorMsg = ref<string | null>(null);

const rolesTabRef = useTemplateRef<{ openCreate: () => void }>("rolesTabRef");
const groupsTabRef = useTemplateRef<{ openCreate: () => void }>("groupsTabRef");
const usersTabRef = useTemplateRef<{ openCreate: () => void }>("usersTabRef");
const bindingsTabRef = useTemplateRef<{ openCreate: () => void }>(
  "bindingsTabRef",
);

const permissionsCatalog = ref<PermissionItem[]>([]);
const roles = ref<RoleDto[]>([]);
const groups = ref<GroupDto[]>([]);
const users = ref<UserDto[]>([]);
const bindings = ref<RoleBindingDto[]>([]);
const feeds = ref<FeedSummary[]>([]);

const canManageRoles = computed(() =>
  auth.hasGlobalPermission("system.roles.manage"),
);
const canManageGroups = computed(() =>
  auth.hasGlobalPermission("system.groups.manage"),
);
const canManageUsers = computed(() =>
  auth.hasGlobalPermission("system.users.manage"),
);

const tabs = computed(() => {
  const items = [
    { label: t("rbac.tabRoles"), value: "roles", icon: "i-lucide-shield" },
    { label: t("rbac.tabGroups"), value: "groups", icon: "i-lucide-users" },
    { label: t("rbac.tabUsers"), value: "users", icon: "i-lucide-user" },
  ];
  if (canManageRoles.value) {
    items.push({
      label: t("rbac.tabBindings"),
      value: "bindings",
      icon: "i-lucide-link",
    });
  }
  if (canManageRoles.value || canManageUsers.value) {
    items.push({
      label: t("rbac.tabInspector"),
      value: "inspector",
      icon: "i-lucide-search-check",
    });
  }
  return items;
});

const primaryActionLabel = computed<string | null>(() => {
  switch (activeTab.value) {
    case "roles":
      return canManageRoles.value ? t("rbac.createRole") : null;
    case "groups":
      return canManageGroups.value ? t("rbac.createGroup") : null;
    case "users":
      return canManageUsers.value ? t("rbac.createUser") : null;
    case "bindings":
      return canManageRoles.value ? t("rbac.createBinding") : null;
    default:
      return null;
  }
});

function triggerPrimaryAction() {
  if (activeTab.value === "roles") rolesTabRef.value?.openCreate();
  else if (activeTab.value === "groups") groupsTabRef.value?.openCreate();
  else if (activeTab.value === "users") usersTabRef.value?.openCreate();
  else if (activeTab.value === "bindings") bindingsTabRef.value?.openCreate();
}

onMounted(() => {
  void loadAll();
});

async function loadAll() {
  loading.value = true;
  errorMsg.value = null;
  try {
    const [permRes, roleRes, groupRes, userRes, bindRes, feedRes] =
      await Promise.all([
        apiClient.GET("/api/v1/rbac/permissions"),
        apiClient.GET("/api/v1/rbac/roles"),
        apiClient.GET("/api/v1/rbac/groups"),
        apiClient.GET("/api/v1/rbac/users"),
        canManageRoles.value
          ? apiClient.GET("/api/v1/rbac/bindings")
          : Promise.resolve({ data: [], error: undefined }),
        apiClient.GET("/api/v1/feeds"),
      ]);

    if (permRes.data) permissionsCatalog.value = permRes.data;
    if (roleRes.data) roles.value = roleRes.data;
    if (groupRes.data) groups.value = groupRes.data;
    if (userRes.data) users.value = userRes.data;
    if (bindRes.data) bindings.value = bindRes.data;
    if (feedRes.data) feeds.value = feedRes.data;

    const firstErr =
      roleRes.error || groupRes.error || userRes.error || bindRes.error;
    if (firstErr) errorMsg.value = formatApiError(firstErr);
  } finally {
    initialLoaded.value = true;
    loading.value = false;
  }
}
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="rbac">
      <template #header>
        <UDashboardNavbar :title="t('rbac.title')">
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
            <UButton
              v-if="primaryActionLabel"
              size="sm"
              icon="i-lucide-plus"
              @click="triggerPrimaryAction"
            >
              {{ primaryActionLabel }}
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

          <UCard v-if="loading && !initialLoaded" :ui="{ body: 'p-0' }">
            <TableSkeleton :rows="5" :columns="4" />
          </UCard>

          <Transition v-else name="wk-tab" mode="out-in">
            <RbacRolesTab
              v-if="activeTab === 'roles'"
              ref="rolesTabRef"
              key="roles"
              :roles="roles"
              :permissions-catalog="permissionsCatalog"
              :can-manage="canManageRoles"
              @changed="loadAll"
            />

            <RbacGroupsTab
              v-else-if="activeTab === 'groups'"
              ref="groupsTabRef"
              key="groups"
              :groups="groups"
              :users="users"
              :can-manage="canManageGroups"
              @changed="loadAll"
            />

            <RbacUsersTab
              v-else-if="activeTab === 'users'"
              ref="usersTabRef"
              key="users"
              :users="users"
              :can-manage="canManageUsers"
              @changed="loadAll"
            />

            <RbacBindingsTab
              v-else-if="activeTab === 'bindings'"
              ref="bindingsTabRef"
              key="bindings"
              :bindings="bindings"
              :roles="roles"
              :users="users"
              :groups="groups"
              :feeds="feeds"
              @changed="loadAll"
            />

            <RbacInspectorTab
              v-else
              key="inspector"
              :users="users"
              :feeds="feeds"
            />
          </Transition>
        </div>
      </template>
    </UDashboardPanel>
  </div>
</template>
