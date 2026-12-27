import { useAuthStore } from "~/stores/auth";

export default defineNuxtRouteMiddleware(async (to) => {
  const auth = useAuthStore();
  if (!auth.loaded) {
    await auth.fetchSession();
  }

  if (auth.setupRequired && to.path !== "/login") {
    return navigateTo("/login");
  }

  if (to.path.startsWith("/publish") && !auth.isAuthenticated) {
    return navigateTo("/login");
  }

  if (to.path.startsWith("/settings/rbac")) {
    if (!auth.isAuthenticated) {
      return navigateTo("/login");
    }
    if (!auth.canManageRbac) {
      return navigateTo("/");
    }
  }
});
