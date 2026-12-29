<script setup lang="ts">
import { apiClient, copyToClipboard, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";

type OnboardingResult = components["schemas"]["GpoOnboardingResult"];

const props = defineProps<{
  feedSlug: string;
  initialToken?: string;
}>();

const open = defineModel<boolean>("open", { default: false });

const { t } = useI18n();
const toast = useToast();

const rawToken = ref(props.initialToken ?? "");
const explicitSource = ref(false);
const loading = ref(false);
const errorMsg = ref<string | null>(null);
const result = ref<OnboardingResult | null>(null);
const copiedKey = ref<string | null>(null);
const activeTab = ref("admx");

watch(
  () => props.initialToken,
  (val) => {
    rawToken.value = val ?? "";
  },
);

watch(open, (isOpen) => {
  if (isOpen) {
    void loadSnippets();
  }
});

async function loadSnippets() {
  loading.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/onboarding",
      {
        params: { path: { feedSlug: props.feedSlug } },
        body: {
          rawToken: rawToken.value.trim() || null,
          explicitSource: explicitSource.value,
        },
      },
    );
    if (error || !data) {
      errorMsg.value = formatApiError(error);
      return;
    }
    result.value = data;
  } finally {
    loading.value = false;
  }
}

async function copyText(key: string, text: string) {
  const ok = await copyToClipboard(text);
  if (ok) {
    copiedKey.value = key;
    setTimeout(() => {
      if (copiedKey.value === key) copiedKey.value = null;
    }, 1800);
  }
  toast.add({
    title: ok
      ? t("common.copiedToClipboard")
      : t("common.clipboardUnavailable"),
    icon: ok ? "i-lucide-check" : "i-lucide-circle-alert",
    color: ok ? "success" : "warning",
  });
}

function downloadFile(filename: string, content: string, mime: string) {
  const blob = new Blob([content], { type: mime });
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = filename;
  a.click();
  URL.revokeObjectURL(url);
}

const tabs = computed(() => [
  { label: t("onboarding.tabAdmx"), value: "admx", icon: "i-lucide-file-json" },
  { label: t("onboarding.tabReg"), value: "reg", icon: "i-lucide-file-code" },
  { label: t("onboarding.tabPs"), value: "ps", icon: "i-lucide-terminal" },
  { label: t("onboarding.tabIntune"), value: "intune", icon: "i-lucide-cloud" },
]);

const activeSnippet = computed(() => {
  if (!result.value) return null;
  if (activeTab.value === "admx") {
    return {
      key: "admx",
      filename: `wingkitty-${props.feedSlug}-additional-sources.json`,
      mime: "application/json",
      content: result.value.admxAdditionalSourcesJson,
    };
  }
  if (activeTab.value === "reg") {
    return {
      key: "reg",
      filename: `wingkitty-${props.feedSlug}.reg`,
      mime: "text/plain",
      content: result.value.registryFileContent,
    };
  }
  if (activeTab.value === "ps") {
    return {
      key: "ps",
      filename: `wingkitty-${props.feedSlug}-onboarding.ps1`,
      mime: "text/plain",
      content: result.value.powerShellScript,
    };
  }
  return null;
});
</script>

<template>
  <UModal
    v-model:open="open"
    :title="t('onboarding.title')"
    :description="t('onboarding.subtitle')"
    :ui="{ content: 'sm:max-w-3xl' }"
  >
    <template #body>
      <div class="space-y-4">
        <div class="grid gap-4 sm:grid-cols-2">
          <UFormField :label="t('onboarding.tokenInput')">
            <UInput
              v-model="rawToken"
              placeholder="wk_..."
              class="w-full font-mono"
            />
          </UFormField>

          <div class="flex items-end justify-between gap-3 pb-0.5">
            <USwitch
              v-model="explicitSource"
              :label="t('onboarding.explicitSource')"
            />
            <UButton
              size="sm"
              variant="soft"
              color="neutral"
              :loading="loading"
              icon="i-lucide-refresh-cw"
              @click="loadSnippets"
            >
              {{ t("onboarding.regenerate") }}
            </UButton>
          </div>
        </div>

        <UAlert
          v-if="errorMsg"
          color="error"
          variant="subtle"
          icon="i-lucide-circle-alert"
          :description="errorMsg"
        />

        <div v-if="loading" class="space-y-4" aria-busy="true">
          <div
            class="flex items-center justify-between gap-3 rounded-lg border border-default bg-muted px-3.5 py-3"
          >
            <div class="min-w-0 flex-1 space-y-1.5">
              <USkeleton class="h-3 w-20" />
              <USkeleton class="h-3.5 w-3/4" />
            </div>
            <USkeleton class="h-7 w-16 shrink-0" />
          </div>

          <div class="flex items-center gap-4 border-b border-default pb-2.5">
            <USkeleton v-for="i in 4" :key="i" class="h-4 w-20" />
          </div>

          <div
            class="overflow-hidden rounded-lg border border-default bg-muted"
          >
            <div
              class="flex items-center justify-between border-b border-default px-3.5 py-2.5"
            >
              <USkeleton class="h-3.5 w-48" />
              <div class="flex items-center gap-2">
                <USkeleton class="h-6 w-14" />
                <USkeleton class="h-6 w-20" />
              </div>
            </div>
            <div class="space-y-2.5 p-3.5">
              <USkeleton class="h-3.5 w-1/3" />
              <USkeleton class="h-3.5 w-5/6" />
              <USkeleton class="h-3.5 w-2/3" />
              <USkeleton class="h-3.5 w-3/4" />
              <USkeleton class="h-3.5 w-1/2" />
              <USkeleton class="h-3.5 w-4/5" />
            </div>
          </div>
        </div>

        <div v-else-if="result" class="space-y-4">
          <div
            class="flex items-center justify-between gap-3 rounded-lg border border-default bg-accented px-3.5 py-2.5"
          >
            <div class="min-w-0">
              <div class="text-xs text-muted">
                {{ t("onboarding.sourceUrl") }}
              </div>
              <div class="truncate font-mono text-xs text-highlighted">
                {{ result.sourceUrl }}
              </div>
            </div>
            <UButton
              size="xs"
              variant="ghost"
              color="neutral"
              :icon="copiedKey === 'url' ? 'i-lucide-check' : 'i-lucide-copy'"
              @click="copyText('url', result.sourceUrl)"
            >
              {{ copiedKey === "url" ? t("common.copied") : t("common.copy") }}
            </UButton>
          </div>

          <UTabs
            v-model="activeTab"
            :items="tabs"
            :content="false"
            color="primary"
            variant="link"
          />

          <Transition name="wk-tab" mode="out-in">
            <div
              v-if="activeSnippet"
              :key="activeSnippet.key"
              class="overflow-hidden rounded-lg border border-default bg-muted"
            >
              <div
                class="flex items-center justify-between gap-2 border-b border-default px-3.5 py-2"
              >
                <span class="truncate font-mono text-xs text-muted">
                  {{ activeSnippet.filename }}
                </span>
                <div class="flex shrink-0 items-center gap-1.5">
                  <UButton
                    size="xs"
                    variant="ghost"
                    color="neutral"
                    :icon="
                      copiedKey === activeSnippet.key
                        ? 'i-lucide-check'
                        : 'i-lucide-copy'
                    "
                    @click="copyText(activeSnippet.key, activeSnippet.content)"
                  >
                    {{
                      copiedKey === activeSnippet.key
                        ? t("common.copied")
                        : t("common.copy")
                    }}
                  </UButton>
                  <UButton
                    size="xs"
                    variant="soft"
                    color="neutral"
                    icon="i-lucide-download"
                    @click="
                      downloadFile(
                        activeSnippet.filename,
                        activeSnippet.content,
                        activeSnippet.mime,
                      )
                    "
                  >
                    {{ t("common.download") }}
                  </UButton>
                </div>
              </div>
              <pre
                class="max-h-72 overflow-auto p-3.5 font-mono text-xs leading-relaxed text-default"
                >{{ activeSnippet.content }}</pre>
            </div>

            <div v-else key="intune" class="space-y-3">
              <div
                class="overflow-hidden rounded-lg border border-default bg-muted"
              >
                <div
                  class="flex items-center justify-between border-b border-default px-3.5 py-2"
                >
                  <span class="text-xs font-medium text-muted">
                    {{ t("onboarding.intunePath") }}
                  </span>
                  <UButton
                    size="xs"
                    variant="ghost"
                    color="neutral"
                    :icon="
                      copiedKey === 'omaPath'
                        ? 'i-lucide-check'
                        : 'i-lucide-copy'
                    "
                    @click="copyText('omaPath', result.intuneOmaUriPath)"
                  >
                    {{
                      copiedKey === "omaPath"
                        ? t("common.copied")
                        : t("common.copy")
                    }}
                  </UButton>
                </div>
                <div class="p-3.5 font-mono text-xs text-highlighted">
                  {{ result.intuneOmaUriPath }}
                </div>
              </div>

              <div
                class="overflow-hidden rounded-lg border border-default bg-muted"
              >
                <div
                  class="flex items-center justify-between border-b border-default px-3.5 py-2"
                >
                  <span class="text-xs font-medium text-muted">
                    {{ t("onboarding.intuneValue") }}
                  </span>
                  <UButton
                    size="xs"
                    variant="ghost"
                    color="neutral"
                    :icon="
                      copiedKey === 'omaVal'
                        ? 'i-lucide-check'
                        : 'i-lucide-copy'
                    "
                    @click="copyText('omaVal', result.intuneOmaUriValue)"
                  >
                    {{
                      copiedKey === "omaVal"
                        ? t("common.copied")
                        : t("common.copy")
                    }}
                  </UButton>
                </div>
                <pre
                  class="max-h-48 overflow-auto p-3.5 font-mono text-xs leading-relaxed text-default"
                  >{{ result.intuneOmaUriValue }}</pre>
              </div>
            </div>
          </Transition>
        </div>
      </div>
    </template>

    <template #footer>
      <UButton variant="ghost" color="neutral" @click="open = false">
        {{ t("common.close") }}
      </UButton>
    </template>
  </UModal>
</template>
