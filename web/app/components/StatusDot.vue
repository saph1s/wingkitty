<script setup lang="ts">
const props = withDefaults(
  defineProps<{
    tone?: "success" | "warning" | "error" | "primary" | "neutral";
    label?: string;
    mono?: boolean;
  }>(),
  {
    tone: "neutral",
    label: "",
    mono: false,
  },
);

const toneClass = computed(() => {
  switch (props.tone) {
    case "success":
      return "text-success";
    case "warning":
      return "text-warning";
    case "error":
      return "text-error";
    case "primary":
      return "text-primary";
    default:
      return "text-muted";
  }
});
</script>

<template>
  <span
    :role="label || $slots.default ? undefined : 'img'"
    class="inline-flex items-center gap-1.5 text-xs font-medium"
    :class="[toneClass, mono ? 'font-mono' : '']"
  >
    <span
      aria-hidden="true"
      class="size-1.5 shrink-0 rounded-full bg-current"
    />
    <span v-if="label || $slots.default" class="truncate">
      <slot>{{ label }}</slot>
    </span>
  </span>
</template>
