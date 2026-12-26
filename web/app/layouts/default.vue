<script setup lang="ts">
const {t, locale, setLocale} = useI18n();
const colorMode = useColorMode();

const navItems = computed(() => [
  {label: t("nav.dashboard"), icon: "i-lucide-layout-dashboard", to: "/"},
  {label: t("nav.feeds"), icon: "i-lucide-layers", to: "/", disabled: true},
  {
    label: t("nav.catalog"),
    icon: "i-lucide-package",
    to: "/",
    disabled: true,
  },
  {label: t("nav.publish"), icon: "i-lucide-upload", to: "/", disabled: true},
  {
    label: t("nav.approvals"),
    icon: "i-lucide-shield-check",
    to: "/",
    disabled: true,
  },
  {
    label: t("nav.mirror"),
    icon: "i-lucide-git-fork",
    to: "/",
    disabled: true,
  },
  {
    label: t("nav.profiles"),
    icon: "i-lucide-laptop",
    to: "/",
    disabled: true,
  },
  {
    label: t("nav.settings"),
    icon: "i-lucide-settings",
    to: "/",
    disabled: true,
  },
]);

function toggleLocale() {
  setLocale(locale.value === "en" ? "ru" : "en");
}

function toggleColorMode() {
  colorMode.preference = colorMode.value === "dark" ? "light" : "dark";
}
</script>

<template>
  <div class="flex min-h-screen bg-default text-default">
    <aside
      class="flex w-64 shrink-0 flex-col border-r border-default bg-elevated/50 p-4"
    >
      <div class="mb-6 flex items-center gap-2.5 px-2">
        <UIcon name="i-lucide-cat" class="size-6 text-primary"/>
        <div>
          <div class="text-base font-semibold leading-tight">
            {{ t("app.name") }}
          </div>
          <div class="text-xs text-muted">{{ t("app.tagline") }}</div>
        </div>
      </div>

      <UNavigationMenu
        orientation="vertical"
        :items="navItems"
        class="flex-1"
      />

      <div
        class="mt-4 flex items-center justify-between border-t border-default pt-3"
      >
        <UButton
          size="xs"
          variant="ghost"
          color="neutral"
          icon="i-lucide-languages"
          @click="toggleLocale"
        >
          {{ locale.toUpperCase() }}
        </UButton>
        <UButton
          size="xs"
          variant="ghost"
          color="neutral"
          :icon="colorMode.value === 'dark' ? 'i-lucide-sun' : 'i-lucide-moon'"
          @click="toggleColorMode"
        />
      </div>
    </aside>

    <main class="flex-1 overflow-y-auto p-6 lg:p-8">
      <slot/>
    </main>
  </div>
</template>
