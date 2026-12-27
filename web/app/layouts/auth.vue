<script setup lang="ts">
const { t, locale, setLocale } = useI18n();

function toggleLocale() {
  setLocale(locale.value === "en" ? "ru" : "en");
}
</script>

<template>
  <div class="flex min-h-dvh flex-col bg-default text-default">
    <header
      class="flex h-14 items-center justify-between border-b border-default px-6"
    >
      <NuxtLink to="/" class="flex items-center gap-2 text-highlighted">
        <UIcon name="i-lucide-cat" class="size-5 shrink-0 text-primary" />
        <span class="text-base font-semibold">{{ t("app.name") }}</span>
      </NuxtLink>

      <div class="flex items-center gap-1">
        <UButton
          size="sm"
          variant="ghost"
          color="neutral"
          icon="i-lucide-languages"
          @click="toggleLocale"
        >
          {{ locale.toUpperCase() }}
        </UButton>
        <UColorModeButton size="sm" />
      </div>
    </header>

    <main class="flex flex-1 items-center justify-center px-4 py-12">
      <slot />
    </main>
  </div>
</template>
