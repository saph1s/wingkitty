<script setup lang="ts">
import type {
  CommandPaletteGroup,
  CommandPaletteItem,
  NavigationMenuItem,
} from "@nuxt/ui";
import { apiClient } from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type FeedSummary = components["schemas"]["FeedSummaryDto"];

const { t, locale, setLocale } = useI18n();
const auth = useAuthStore();

const sidebarFeeds = ref<FeedSummary[]>([]);
let quickFeedsReqId = 0;

async function loadQuickFeeds() {
  const reqId = ++quickFeedsReqId;
  try {
    const { data, error } = await apiClient.GET("/api/v1/feeds");
    if (reqId !== quickFeedsReqId) return;
    if (error || !data) {
      sidebarFeeds.value = [];
      return;
    }
    sidebarFeeds.value = data;
  } catch {
    if (reqId === quickFeedsReqId) sidebarFeeds.value = [];
  }
}

onMounted(async () => {
  await auth.fetchSession();
  void loadQuickFeeds();
});

watch([() => auth.isAuthenticated, () => auth.feedsVersion], () => {
  void loadQuickFeeds();
});

const navGroups = computed<NavigationMenuItem[][]>(() => {
  const registryItems: NavigationMenuItem[] = [
    {
      label: t("nav.sectionRegistry"),
      type: "label",
    },
    {
      label: t("nav.dashboard"),
      icon: "i-lucide-layout-dashboard",
      to: "/",
      exact: true,
    },
    {
      label: t("nav.feeds"),
      icon: "i-lucide-layers",
      to: "/feeds",
      badge:
        sidebarFeeds.value.length > 0
          ? String(sidebarFeeds.value.length)
          : undefined,
    },
  ];

  if (auth.canBrowseUpstream) {
    registryItems.push({
      label: t("nav.upstream"),
      icon: "i-lucide-globe",
      to: "/upstream",
    });
  }

  if (auth.isAuthenticated) {
    registryItems.push(
      {
        label: t("nav.publish"),
        icon: "i-lucide-upload",
        to: "/publish",
      },
      {
        label: t("nav.approvals"),
        icon: "i-lucide-clipboard-check",
        to: "/approvals",
      },
    );
  }

  const groups: NavigationMenuItem[][] = [registryItems];

  const adminItems: NavigationMenuItem[] = [];
  if (auth.canManageRbac) {
    adminItems.push({
      label: t("nav.rbac"),
      icon: "i-lucide-shield-check",
      to: "/settings/rbac",
    });
  }
  if (auth.canReadAudit) {
    adminItems.push({
      label: t("nav.audit"),
      icon: "i-lucide-scroll-text",
      to: "/settings/audit",
    });
  }
  if (auth.canManageNotifications) {
    adminItems.push({
      label: t("nav.notifications"),
      icon: "i-lucide-bell",
      to: "/settings/notifications",
    });
  }

  if (adminItems.length > 0) {
    groups.push([
      {
        label: t("nav.sectionAdmin"),
        type: "label",
      },
      ...adminItems,
    ]);
  }

  return groups;
});

const searchGroups = computed<CommandPaletteGroup<CommandPaletteItem>[]>(() => {
  const navCommands: CommandPaletteItem[] = [
    {
      id: "nav-overview",
      label: t("nav.dashboard"),
      icon: "i-lucide-layout-dashboard",
      to: "/",
    },
    {
      id: "nav-feeds",
      label: t("nav.feeds"),
      icon: "i-lucide-layers",
      to: "/feeds",
    },
  ];

  if (auth.canBrowseUpstream) {
    navCommands.push({
      id: "nav-upstream",
      label: t("nav.upstream"),
      icon: "i-lucide-globe",
      to: "/upstream",
    });
  }

  if (auth.isAuthenticated) {
    navCommands.push(
      {
        id: "nav-publish",
        label: t("nav.publish"),
        icon: "i-lucide-upload",
        to: "/publish",
      },
      {
        id: "nav-approvals",
        label: t("nav.approvals"),
        icon: "i-lucide-clipboard-check",
        to: "/approvals",
      },
    );
  }

  if (auth.canManageRbac) {
    navCommands.push({
      id: "nav-rbac",
      label: t("nav.rbac"),
      icon: "i-lucide-shield-check",
      to: "/settings/rbac",
    });
  }

  if (auth.canReadAudit) {
    navCommands.push({
      id: "nav-audit",
      label: t("nav.audit"),
      icon: "i-lucide-scroll-text",
      to: "/settings/audit",
    });
  }

  if (auth.canManageNotifications) {
    navCommands.push({
      id: "nav-notifications",
      label: t("nav.notifications"),
      icon: "i-lucide-bell",
      to: "/settings/notifications",
    });
  }

  const groups: CommandPaletteGroup<CommandPaletteItem>[] = [
    {
      id: "navigation",
      label: t("nav.commandNavigation"),
      items: navCommands,
    },
  ];

  if (sidebarFeeds.value.length > 0) {
    groups.push({
      id: "feeds",
      label: t("nav.feeds"),
      items: sidebarFeeds.value.map((f) => ({
        id: `feed-${f.slug}`,
        label: f.displayName,
        suffix: f.slug,
        icon: "i-lucide-package",
        to: `/feeds/${f.slug}`,
      })),
    });
  }

  groups.push({
    id: "preferences",
    label: t("nav.commandPreferences"),
    items: [
      {
        id: "switch-locale",
        label:
          locale.value === "en"
            ? t("nav.switchToRussian")
            : t("nav.switchToEnglish"),
        icon: "i-lucide-languages",
        onSelect: () => toggleLocale(),
      },
    ],
  });

  return groups;
});

function toggleLocale() {
  void setLocale(locale.value === "en" ? "ru" : "en");
}
</script>

<template>
  <UDashboardGroup storage="local" storage-key="wingkitty-shell" unit="px">
    <UDashboardSidebar
      id="main-sidebar"
      collapsible
      resizable
      :min-size="220"
      :default-size="248"
      :max-size="300"
      :ui="{
        root: 'bg-muted',
        footer: 'border-t border-default px-3 py-2.5',
      }"
    >
      <template #header="{ collapsed }">
        <NuxtLink
          to="/"
          :aria-label="collapsed ? t('app.name') : undefined"
          class="flex min-w-0 items-center gap-2 text-highlighted"
          :class="collapsed ? 'mx-auto' : 'w-full'"
        >
          <UIcon name="i-lucide-cat" class="size-5 shrink-0 text-primary" />
          <span v-if="!collapsed" class="truncate text-base font-semibold">
            {{ t("app.name") }}
          </span>
        </NuxtLink>
      </template>

      <template #default="{ collapsed }">
        <UDashboardSearchButton
          :collapsed="collapsed"
          :label="t('common.search')"
          variant="outline"
          color="neutral"
          class="w-full"
        />

        <UNavigationMenu
          :collapsed="collapsed"
          :items="navGroups"
          orientation="vertical"
          tooltip
        />

        <div
          v-if="auth.loaded && !auth.isAuthenticated"
          class="mt-auto flex items-center gap-1 pt-2"
          :class="collapsed ? 'flex-col' : 'justify-between'"
        >
          <UButton
            size="xs"
            variant="ghost"
            color="neutral"
            icon="i-lucide-languages"
            :square="collapsed"
            :title="t('nav.switchLanguage')"
            :aria-label="t('nav.switchLanguage')"
            @click="toggleLocale"
          >
            <span v-if="!collapsed" class="font-mono">
              {{ locale.toUpperCase() }}
            </span>
          </UButton>
          <UColorModeButton size="xs" />
        </div>
      </template>

      <template #footer="{ collapsed }">
        <div
          v-if="!auth.loaded"
          class="flex items-center gap-2.5 px-2 py-2"
          :class="collapsed ? 'justify-center' : 'w-full'"
        >
          <USkeleton class="size-7 shrink-0 rounded-full" />
          <div v-if="!collapsed" class="min-w-0 flex-1 space-y-1.5">
            <USkeleton class="h-3.5 w-24" />
            <USkeleton class="h-3 w-32" />
          </div>
        </div>

        <UserMenu v-else-if="auth.isAuthenticated" :collapsed="collapsed" />

        <UButton
          v-else
          to="/login"
          block
          size="sm"
          color="neutral"
          variant="soft"
          icon="i-lucide-log-in"
          :square="collapsed"
          :label="collapsed ? undefined : t('nav.signIn')"
          :aria-label="collapsed ? t('nav.signIn') : undefined"
        />
      </template>
    </UDashboardSidebar>

    <UDashboardSearch
      :groups="searchGroups"
      :placeholder="t('common.search')"
    />

    <slot />
  </UDashboardGroup>
</template>
