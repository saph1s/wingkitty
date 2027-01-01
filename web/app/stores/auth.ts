import { defineStore } from "pinia";
import { apiClient, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";

export type AuthMeResponse = components["schemas"]["AuthMeResponse"];

export const useAuthStore = defineStore("auth", () => {
  const session = ref<AuthMeResponse | null>(null);
  const loaded = ref(false);
  const loading = ref(false);
  const feedsVersion = ref(0);
  let inflightSession: Promise<AuthMeResponse | null> | null = null;
  let sessionReqId = 0;

  function notifyFeedsChanged() {
    feedsVersion.value++;
  }

  const isAuthenticated = computed(() => session.value?.authenticated === true);
  const setupRequired = computed(() => session.value?.setupRequired === true);
  const oidcEnabled = computed(() => session.value?.oidcEnabled === true);
  const globalPermissions = computed(
    () => session.value?.globalPermissions ?? [],
  );

  function hasGlobalPermission(permission: string): boolean {
    return globalPermissions.value.includes(permission);
  }

  const canManageRbac = computed(
    () =>
      hasGlobalPermission("system.roles.manage") ||
      hasGlobalPermission("system.users.manage") ||
      hasGlobalPermission("system.groups.manage"),
  );

  const canCreateFeed = computed(() =>
    hasGlobalPermission("system.feeds.create"),
  );

  const canReadAudit = computed(() => hasGlobalPermission("system.audit.read"));

  const canManageAuditCheckpoints = computed(() =>
    hasGlobalPermission("system.settings.manage"),
  );

  const canManageNotifications = computed(() =>
    hasGlobalPermission("system.webhooks.manage"),
  );

  const canBrowseUpstream = computed(
    () => session.value?.canBrowseUpstream === true,
  );

  async function fetchSession(force = false): Promise<AuthMeResponse | null> {
    if (loaded.value && !force) return session.value;
    if (inflightSession && !force) return inflightSession;

    const reqId = ++sessionReqId;
    loading.value = true;
    const request = (async () => {
      try {
        const { data, error } = await apiClient.GET("/api/v1/auth/me");
        if (reqId !== sessionReqId) return session.value;
        if (!error && data) {
          session.value = data;
          loaded.value = true;
        }
        return session.value;
      } catch {
        return session.value;
      } finally {
        if (reqId === sessionReqId) {
          loading.value = false;
          inflightSession = null;
        }
      }
    })();

    inflightSession = request;
    return request;
  }

  async function loginLocal(
    username: string,
    password: string,
    fallbackError?: string,
  ): Promise<{ ok: boolean; error?: string }> {
    const { data, error } = await apiClient.POST("/api/v1/auth/login", {
      body: { username, password },
    });
    if (error || !data) {
      return {
        ok: false,
        error: formatApiError(error, fallbackError),
      };
    }
    sessionReqId++;
    inflightSession = null;
    loading.value = false;
    session.value = data;
    loaded.value = true;
    return { ok: true };
  }

  async function setupInitialAdmin(
    payload: {
      username: string;
      password: string;
      email?: string | null;
      displayName?: string | null;
    },
    fallbackError?: string,
  ): Promise<{ ok: boolean; error?: string }> {
    const { data, error } = await apiClient.POST("/api/v1/auth/setup", {
      body: {
        username: payload.username,
        password: payload.password,
        email: payload.email || null,
        displayName: payload.displayName || null,
      },
    });
    if (error || !data) {
      return {
        ok: false,
        error: formatApiError(error, fallbackError),
      };
    }
    sessionReqId++;
    inflightSession = null;
    loading.value = false;
    session.value = data;
    loaded.value = true;
    return { ok: true };
  }

  async function logout(): Promise<void> {
    try {
      await apiClient.POST("/api/v1/auth/logout");
    } finally {
      sessionReqId++;
      inflightSession = null;
      session.value = null;
      loaded.value = false;
      loading.value = false;
      await fetchSession(true);
    }
  }

  return {
    session,
    loaded,
    loading,
    feedsVersion,
    isAuthenticated,
    setupRequired,
    oidcEnabled,
    globalPermissions,
    canManageRbac,
    canCreateFeed,
    canReadAudit,
    canManageAuditCheckpoints,
    canManageNotifications,
    canBrowseUpstream,
    hasGlobalPermission,
    notifyFeedsChanged,
    fetchSession,
    loginLocal,
    setupInitialAdmin,
    logout,
  };
});
