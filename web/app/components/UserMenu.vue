<script setup lang="ts">
import type { DropdownMenuItem } from "@nuxt/ui";
import { useAuthStore } from "~/stores/auth";

const props = defineProps<{
  collapsed?: boolean;
}>();

const { t, locale, setLocale } = useI18n();
const colorMode = useColorMode();
const auth = useAuthStore();
const router = useRouter();

const displayName = computed(
  () => auth.session?.displayName || auth.session?.username || "",
);

const subtitle = computed(() => {
  if (auth.session?.email) return auth.session.email;
  if (auth.session?.username && auth.session?.displayName)
    return `@${auth.session.username}`;
  return authSourceLabel.value;
});

const authSourceLabel = computed(() => {
  const src = auth.session?.identitySource;
  if (!src) return "";
  if (src.toLowerCase() === "oidc") return "SSO";
  return src;
});

const userInitials = computed(() => {
  const source = auth.session?.displayName || auth.session?.username || "WK";
  return source
    .split(/\s+/)
    .filter(Boolean)
    .slice(0, 2)
    .map((part) => part[0]?.toUpperCase() ?? "")
    .join("");
});

async function handleSignOut() {
  await auth.logout();
  await router.push("/login");
}

const items = computed<DropdownMenuItem[][]>(() => [
  [
    {
      type: "label",
      slot: "account",
      label: displayName.value,
    },
  ],
  [
    {
      label: t("nav.appearance"),
      icon: "i-lucide-sun-moon",
      children: [
        {
          label: t("nav.themeSystem"),
          icon: "i-lucide-monitor",
          type: "checkbox",
          checked: colorMode.preference === "system",
          onUpdateChecked: (checked: boolean) => {
            if (checked) colorMode.preference = "system";
          },
          onSelect: (e: Event) => {
            e.preventDefault();
            colorMode.preference = "system";
          },
        },
        {
          label: t("nav.themeLight"),
          icon: "i-lucide-sun",
          type: "checkbox",
          checked: colorMode.preference === "light",
          onUpdateChecked: (checked: boolean) => {
            if (checked) colorMode.preference = "light";
          },
          onSelect: (e: Event) => {
            e.preventDefault();
            colorMode.preference = "light";
          },
        },
        {
          label: t("nav.themeDark"),
          icon: "i-lucide-moon",
          type: "checkbox",
          checked: colorMode.preference === "dark",
          onUpdateChecked: (checked: boolean) => {
            if (checked) colorMode.preference = "dark";
          },
          onSelect: (e: Event) => {
            e.preventDefault();
            colorMode.preference = "dark";
          },
        },
      ],
    },
    {
      label: t("nav.language"),
      icon: "i-lucide-languages",
      children: [
        {
          label: "English",
          type: "checkbox",
          checked: locale.value === "en",
          onUpdateChecked: (checked: boolean) => {
            if (checked) setLocale("en");
          },
          onSelect: (e: Event) => {
            e.preventDefault();
            setLocale("en");
          },
        },
        {
          label: "Русский",
          type: "checkbox",
          checked: locale.value === "ru",
          onUpdateChecked: (checked: boolean) => {
            if (checked) setLocale("ru");
          },
          onSelect: (e: Event) => {
            e.preventDefault();
            setLocale("ru");
          },
        },
      ],
    },
  ],
  [
    {
      label: t("nav.signOut"),
      icon: "i-lucide-log-out",
      color: "error",
      onSelect: () => {
        void handleSignOut();
      },
    },
  ],
]);
</script>

<template>
  <UDropdownMenu
    :items="items"
    :content="{
      align: 'center',
      side: 'top',
      sideOffset: 8,
      collisionPadding: 12,
    }"
    :ui="{
      content: props.collapsed
        ? 'w-60 rounded-xl bg-elevated'
        : 'w-(--reka-dropdown-menu-trigger-width) min-w-56 rounded-xl bg-elevated',
      label: 'px-2 py-2 font-normal',
      item: 'items-center px-2 py-2',
      itemLeadingIcon: 'size-4',
      itemTrailingIcon: 'size-4',
    }"
  >
    <UButton
      color="neutral"
      variant="ghost"
      block
      :square="props.collapsed"
      class="data-[state=open]:bg-elevated"
      :ui="{
        base: props.collapsed
          ? 'justify-center p-1.5'
          : 'justify-start gap-2.5 px-2 py-2 text-left',
      }"
    >
      <UAvatar
        :text="userInitials"
        size="sm"
        :ui="{
          root: 'shrink-0 bg-primary/10 ring-1 ring-inset ring-primary/20',
          fallback: 'text-xs font-medium text-primary',
        }"
      />

      <span v-if="!props.collapsed" class="min-w-0 flex-1">
        <span
          class="block truncate text-sm font-medium leading-tight text-highlighted"
        >
          {{ displayName }}
        </span>
        <span
          class="mt-0.5 block truncate text-xs font-normal leading-tight text-muted"
        >
          {{ subtitle }}
        </span>
      </span>

      <UIcon
        v-if="!props.collapsed"
        name="i-lucide-chevrons-up-down"
        class="ms-auto size-4 shrink-0 text-dimmed"
      />
    </UButton>

    <template #account>
      <div class="flex min-w-0 flex-1 items-center gap-2.5">
        <UAvatar
          :text="userInitials"
          size="sm"
          :ui="{
            root: 'shrink-0 bg-primary/10 ring-1 ring-inset ring-primary/20',
            fallback: 'text-xs font-medium text-primary',
          }"
        />
        <div class="min-w-0 flex-1">
          <div
            class="truncate text-sm font-medium leading-tight text-highlighted"
          >
            {{ displayName }}
          </div>
          <div class="mt-0.5 truncate text-xs leading-tight text-muted">
            {{ subtitle }}
          </div>
        </div>
        <span
          v-if="authSourceLabel"
          class="shrink-0 rounded bg-accented px-1.5 py-0.5 font-mono text-xs text-muted"
        >
          {{ authSourceLabel }}
        </span>
      </div>
    </template>
  </UDropdownMenu>
</template>
