import { useAuthStore } from "~/stores/auth";

export default defineNuxtRouteMiddleware(async (to) => {
  const auth = useAuthStore();
  if (!auth.loaded) {
    await auth.fetchSession();
  }

  if (auth.setupRequired && to.path !== "/login") {
    return navigateTo("/login");
  }

  if (
    (to.path.startsWith("/publish") || to.path.startsWith("/approvals")) &&
    !auth.isAuthenticated
  ) {
    return navigateTo("/login");
  }

  if (to.path.startsWith("/upstream")) {
    if (!auth.isAuthenticated) {
      return navigateTo("/login");
    }
    if (!auth.canBrowseUpstream) {
      return navigateTo("/");
    }
  }

  if (to.path.startsWith("/settings/rbac")) {
    if (!auth.isAuthenticated) {
      return navigateTo("/login");
    }
    if (!auth.canManageRbac) {
      return navigateTo("/");
    }
  }

  if (to.path.startsWith("/settings/audit")) {
    if (!auth.isAuthenticated) {
      return navigateTo("/login");
    }
    if (!auth.canReadAudit) {
      return navigateTo("/");
    }
  }

  if (to.path.startsWith("/settings/notifications")) {
    if (!auth.isAuthenticated) {
      return navigateTo("/login");
    }
    if (!auth.canManageNotifications) {
      return navigateTo("/");
    }
  }
});
