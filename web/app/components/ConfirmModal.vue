<script setup lang="ts">
const props = withDefaults(
  defineProps<{
    title: string;
    description: string;
    confirmLabel?: string;
    cancelLabel?: string;
    color?: "error" | "warning" | "primary";
    loading?: boolean;
  }>(),
  {
    confirmLabel: "",
    cancelLabel: "",
    color: "error",
    loading: false,
  },
);

const open = defineModel<boolean>("open", { default: false });

const emit = defineEmits<{
  confirm: [];
}>();

const { t } = useI18n();
</script>

<template>
  <UModal
    v-model:open="open"
    :title="props.title"
    :ui="{ content: 'sm:max-w-md' }"
  >
    <template #body>
      <p class="text-sm text-muted">
        {{ props.description }}
      </p>
    </template>

    <template #footer>
      <UButton
        variant="ghost"
        color="neutral"
        :disabled="props.loading"
        @click="open = false"
      >
        {{ props.cancelLabel || t("common.cancel") }}
      </UButton>
      <UButton
        :color="props.color"
        :loading="props.loading"
        @click="emit('confirm')"
      >
        {{ props.confirmLabel || t("common.confirm") }}
      </UButton>
    </template>
  </UModal>
</template>
