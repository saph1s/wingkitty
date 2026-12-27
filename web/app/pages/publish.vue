<script setup lang="ts">
import { apiClient, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";
import type { CompletedUpload } from "~/components/ChunkedUploader.vue";

type FeedSummary = components["schemas"]["FeedSummaryDto"];

const route = useRoute();
const router = useRouter();
const { t } = useI18n();
const toast = useToast();

useHead(() => ({
  title: t("publish.title"),
}));

const yamlFileInput = useTemplateRef<HTMLInputElement>("yamlFileInput");

const feeds = ref<FeedSummary[]>([]);
const loadingFeeds = ref(true);
const selectedFeedSlug = ref(String(route.query.feed ?? ""));
const mode = ref("manual");

const submitting = ref(false);
const errorMsg = ref<string | null>(null);

const selectedFeed = computed(
  () => feeds.value.find((f) => f.slug === selectedFeedSlug.value) ?? null,
);

const feedSelectItems = computed(() =>
  feeds.value.map((f) => ({
    label: `${f.displayName} (${f.slug})`,
    value: f.slug,
  })),
);

const modeTabs = computed(() => [
  {
    label: t("publish.modeManual"),
    value: "manual",
    icon: "i-lucide-file-pen-line",
  },
  {
    label: t("publish.modeYaml"),
    value: "yaml",
    icon: "i-lucide-file-code-2",
  },
]);

const archOptions = ["x64", "arm64", "x86", "neutral"];
const installerTypeOptions = [
  "msi",
  "exe",
  "inno",
  "nullsoft",
  "wix",
  "burn",
  "msix",
  "appx",
  "zip",
  "portable",
  "font",
];
const scopeOptions = ["machine", "user"];

const manual = reactive({
  packageIdentifier: "",
  packageVersion: "",
  packageName: "",
  publisher: "",
  license: "Proprietary",
  shortDescription: "",
  moniker: "",
  tagsText: "",
  architecture: "x64",
  installerType: "msi",
  scope: "machine",
  blobSha256: "",
  externalUrl: "",
  installerSha256: "",
  productCode: "",
  upgradeCode: "",
  silentSwitch: "",
  publishImmediately: true,
});

const yamlFiles = ref<Array<{ fileName: string; content: string }>>([
  { fileName: "manifest.yaml", content: "" },
]);
const yamlBoundBlobSha256 = ref("");
const yamlPublishImmediately = ref(true);

onMounted(async () => {
  loadingFeeds.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.GET("/api/v1/feeds");
    if (error) {
      errorMsg.value = formatApiError(error);
      return;
    }
    // Virtual feeds aggregate target feeds and cannot accept direct package publishes.
    feeds.value = (data ?? []).filter((f) => f.feedType !== "Virtual");
    if (
      selectedFeedSlug.value &&
      !feeds.value.some((f) => f.slug === selectedFeedSlug.value)
    ) {
      selectedFeedSlug.value = "";
    }
    if (!selectedFeedSlug.value && feeds.value.length > 0) {
      selectedFeedSlug.value = feeds.value[0]!.slug;
    }
  } finally {
    loadingFeeds.value = false;
  }
});

function onBlobUploaded(result: CompletedUpload) {
  manual.blobSha256 = result.sha256;
  yamlBoundBlobSha256.value = result.sha256;

  const lower = result.fileName.toLowerCase();
  if (lower.endsWith(".msi")) manual.installerType = "msi";
  else if (lower.endsWith(".msix") || lower.endsWith(".msixbundle"))
    manual.installerType = "msix";
  else if (lower.endsWith(".zip")) manual.installerType = "zip";
  else if (lower.endsWith(".otf") || lower.endsWith(".ttf"))
    manual.installerType = "font";
  else if (lower.endsWith(".exe")) manual.installerType = "exe";
}

function addYamlEntry() {
  yamlFiles.value.push({
    fileName: `manifest-${yamlFiles.value.length + 1}.yaml`,
    content: "",
  });
}

function removeYamlEntry(index: number) {
  yamlFiles.value.splice(index, 1);
}

function openYamlPicker() {
  yamlFileInput.value?.click();
}

async function onYamlDiskFilesSelected(event: Event) {
  const input = event.target as HTMLInputElement;
  const files = input.files;
  if (!files || files.length === 0) return;

  const loaded: Array<{ fileName: string; content: string }> = [];
  for (const file of Array.from(files)) {
    loaded.push({ fileName: file.name, content: await file.text() });
  }
  yamlFiles.value = loaded;
  input.value = "";
}

async function submitManual() {
  if (!selectedFeedSlug.value) return;
  submitting.value = true;
  errorMsg.value = null;
  try {
    const tags = manual.tagsText
      .split(",")
      .map((s) => s.trim())
      .filter(Boolean);

    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages",
      {
        params: { path: { feedSlug: selectedFeedSlug.value } },
        body: {
          packageIdentifier: manual.packageIdentifier.trim(),
          packageVersion: manual.packageVersion.trim(),
          packageName: manual.packageName.trim(),
          publisher: manual.publisher.trim(),
          license: manual.license.trim(),
          shortDescription: manual.shortDescription.trim(),
          packageLocale: "en-US",
          moniker: manual.moniker.trim() || null,
          tags: tags.length > 0 ? tags : null,
          publishImmediately: manual.publishImmediately,
          installers: [
            {
              architecture: manual.architecture,
              installerType: manual.installerType,
              scope: manual.scope || null,
              blobSha256: manual.blobSha256.trim() || null,
              externalUrl: manual.blobSha256.trim()
                ? null
                : manual.externalUrl.trim() || null,
              installerSha256: manual.blobSha256.trim()
                ? null
                : manual.installerSha256.trim() || null,
              productCode: manual.productCode.trim() || null,
              upgradeCode: manual.upgradeCode.trim() || null,
              switches: manual.silentSwitch.trim()
                ? { silent: manual.silentSwitch.trim() }
                : null,
            },
          ],
        },
      },
    );

    if (error || !data) {
      errorMsg.value = formatApiError(error, t("publish.publishFailed"));
      return;
    }

    toast.add({
      title: t("publish.publishedSuccess"),
      icon: "i-lucide-check",
      color: "success",
    });
    await router.push(
      `/feeds/${selectedFeedSlug.value}/packages/${encodeURIComponent(data.packageIdentifier)}`,
    );
  } finally {
    submitting.value = false;
  }
}

async function submitYaml() {
  if (!selectedFeedSlug.value) return;
  const nonEmpty = yamlFiles.value.filter((f) => f.content.trim().length > 0);
  if (nonEmpty.length === 0) {
    errorMsg.value = t("publish.yamlEmptyError");
    return;
  }
  submitting.value = true;
  errorMsg.value = null;
  try {
    const bindings = yamlBoundBlobSha256.value.trim()
      ? { "0": yamlBoundBlobSha256.value.trim() }
      : null;

    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/import-yaml",
      {
        params: { path: { feedSlug: selectedFeedSlug.value } },
        body: {
          files: nonEmpty,
          installerBlobBindings: bindings,
          publishImmediately: yamlPublishImmediately.value,
        },
      },
    );

    if (error || !data) {
      errorMsg.value = formatApiError(error, t("publish.yamlImportFailed"));
      return;
    }

    toast.add({
      title: t("publish.publishedSuccess"),
      icon: "i-lucide-check",
      color: "success",
    });
    await router.push(
      `/feeds/${selectedFeedSlug.value}/packages/${encodeURIComponent(data.packageIdentifier)}`,
    );
  } finally {
    submitting.value = false;
  }
}
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="publish">
      <template #header>
        <UDashboardNavbar :title="t('publish.title')">
          <template #leading>
            <UDashboardSidebarCollapse />
          </template>

          <template v-if="selectedFeedSlug" #right>
            <UButton
              :to="`/feeds/${selectedFeedSlug}`"
              size="sm"
              variant="ghost"
              color="neutral"
              icon="i-lucide-arrow-up-right"
            >
              {{ selectedFeedSlug }}
            </UButton>
          </template>
        </UDashboardNavbar>
      </template>

      <template #body>
        <div class="mx-auto w-full max-w-4xl space-y-6">
          <UAlert
            v-if="errorMsg"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="errorMsg"
          />

          <UAlert
            v-if="!loadingFeeds && feeds.length === 0"
            color="warning"
            variant="subtle"
            icon="i-lucide-layers"
            :description="t('publish.noFeedsHint')"
          />

          <UCard :title="t('publish.uploadSection')">
            <div v-if="loadingFeeds" class="space-y-4" aria-busy="true">
              <div class="space-y-2">
                <USkeleton class="h-3.5 w-24" />
                <USkeleton class="h-9 w-full sm:max-w-md" />
              </div>
              <div
                class="flex flex-col items-center justify-center gap-3 rounded-xl border border-dashed border-default px-6 py-10"
              >
                <USkeleton class="size-10 rounded-full" />
                <USkeleton class="h-4 w-56" />
                <USkeleton class="h-3.5 w-40" />
              </div>
            </div>

            <div v-else class="space-y-4">
              <UFormField :label="t('publish.selectFeed')" required>
                <USelect
                  v-model="selectedFeedSlug"
                  :items="feedSelectItems"
                  value-key="value"
                  :placeholder="t('common.selectOption')"
                  :disabled="feeds.length === 0"
                  class="w-full sm:max-w-md"
                />
              </UFormField>

              <ChunkedUploader
                :feed-id="selectedFeed?.id ?? ''"
                @completed="onBlobUploaded"
              />
            </div>
          </UCard>

          <UTabs
            v-model="mode"
            :items="modeTabs"
            :content="false"
            variant="link"
            color="primary"
          />

          <Transition name="wk-tab" mode="out-in">
            <!-- Manual Metadata Form -->
            <UCard v-if="mode === 'manual'" key="manual">
              <form class="space-y-5" @submit.prevent="submitManual">
                <div class="grid gap-4 sm:grid-cols-2">
                  <UFormField :label="t('publish.packageIdentifier')" required>
                    <UInput
                      v-model="manual.packageIdentifier"
                      placeholder="Contoso.MyApp"
                      required
                      class="w-full font-mono"
                    />
                  </UFormField>

                  <UFormField :label="t('publish.packageVersion')" required>
                    <UInput
                      v-model="manual.packageVersion"
                      placeholder="1.0.0"
                      required
                      class="w-full font-mono"
                    />
                  </UFormField>

                  <UFormField :label="t('publish.packageName')" required>
                    <UInput
                      v-model="manual.packageName"
                      required
                      class="w-full"
                    />
                  </UFormField>

                  <UFormField :label="t('publish.publisher')" required>
                    <UInput
                      v-model="manual.publisher"
                      required
                      class="w-full"
                    />
                  </UFormField>

                  <UFormField :label="t('publish.license')" required>
                    <UInput v-model="manual.license" required class="w-full" />
                  </UFormField>

                  <UFormField :label="t('publish.moniker')">
                    <UInput v-model="manual.moniker" class="w-full font-mono" />
                  </UFormField>
                </div>

                <div class="grid gap-4 sm:grid-cols-2">
                  <UFormField :label="t('publish.shortDescription')" required>
                    <UInput
                      v-model="manual.shortDescription"
                      required
                      class="w-full"
                    />
                  </UFormField>

                  <UFormField :label="t('publish.tags')">
                    <UInput
                      v-model="manual.tagsText"
                      placeholder="internal, productivity, agent"
                      class="w-full"
                    />
                  </UFormField>
                </div>

                <USeparator />

                <div class="grid gap-4 sm:grid-cols-3">
                  <UFormField :label="t('publish.architecture')">
                    <USelect
                      v-model="manual.architecture"
                      :items="archOptions"
                      class="w-full"
                    />
                  </UFormField>

                  <UFormField :label="t('publish.installerType')">
                    <USelect
                      v-model="manual.installerType"
                      :items="installerTypeOptions"
                      class="w-full"
                    />
                  </UFormField>

                  <UFormField :label="t('publish.scope')">
                    <USelect
                      v-model="manual.scope"
                      :items="scopeOptions"
                      class="w-full"
                    />
                  </UFormField>
                </div>

                <div class="grid gap-4 sm:grid-cols-2">
                  <UFormField :label="t('publish.blobSha256')">
                    <UInput
                      v-model="manual.blobSha256"
                      :placeholder="t('publish.blobSha256Placeholder')"
                      class="w-full font-mono"
                    />
                  </UFormField>

                  <UFormField :label="t('publish.silentSwitch')">
                    <UInput
                      v-model="manual.silentSwitch"
                      placeholder="/qn /norestart"
                      class="w-full font-mono"
                    />
                  </UFormField>
                </div>

                <div
                  v-if="!manual.blobSha256.trim()"
                  class="grid gap-4 sm:grid-cols-2"
                >
                  <UFormField :label="t('publish.externalUrl')">
                    <UInput
                      v-model="manual.externalUrl"
                      placeholder="https://"
                      class="w-full font-mono"
                    />
                  </UFormField>
                  <UFormField :label="t('publish.installerSha256')">
                    <UInput
                      v-model="manual.installerSha256"
                      class="w-full font-mono"
                    />
                  </UFormField>
                </div>

                <div class="grid gap-4 sm:grid-cols-2">
                  <UFormField :label="t('publish.productCode')">
                    <UInput
                      v-model="manual.productCode"
                      class="w-full font-mono"
                    />
                  </UFormField>
                  <UFormField :label="t('publish.upgradeCode')">
                    <UInput
                      v-model="manual.upgradeCode"
                      class="w-full font-mono"
                    />
                  </UFormField>
                </div>

                <div
                  class="flex flex-wrap items-center justify-between gap-4 border-t border-default pt-4"
                >
                  <USwitch
                    v-model="manual.publishImmediately"
                    :label="t('publish.publishImmediately')"
                  />
                  <UButton
                    type="submit"
                    :loading="submitting"
                    :disabled="!selectedFeedSlug"
                    icon="i-lucide-upload"
                  >
                    {{ t("publish.submitPublish") }}
                  </UButton>
                </div>
              </form>
            </UCard>

            <!-- WinGet YAML Import -->
            <UCard v-else key="yaml">
              <form class="space-y-4" @submit.prevent="submitYaml">
                <input
                  ref="yamlFileInput"
                  type="file"
                  accept=".yaml,.yml"
                  multiple
                  class="sr-only"
                  @change="onYamlDiskFilesSelected"
                />

                <div class="flex flex-wrap items-center justify-between gap-3">
                  <p class="text-xs text-muted">{{ t("publish.yamlHint") }}</p>
                  <div class="flex items-center gap-2">
                    <UButton
                      type="button"
                      size="xs"
                      variant="soft"
                      color="neutral"
                      icon="i-lucide-folder-open"
                      @click="openYamlPicker"
                    >
                      {{ t("publish.loadYamlFromDisk") }}
                    </UButton>
                    <UButton
                      type="button"
                      size="xs"
                      variant="outline"
                      color="neutral"
                      icon="i-lucide-plus"
                      @click="addYamlEntry"
                    >
                      {{ t("publish.addYamlFile") }}
                    </UButton>
                  </div>
                </div>

                <div
                  v-for="(file, idx) in yamlFiles"
                  :key="idx"
                  class="overflow-hidden rounded-lg border border-default bg-muted"
                >
                  <div
                    class="flex items-center justify-between gap-2 border-b border-default px-3 py-2"
                  >
                    <UInput
                      v-model="file.fileName"
                      size="xs"
                      variant="ghost"
                      class="flex-1 font-mono"
                    />
                    <UButton
                      v-if="yamlFiles.length > 1"
                      type="button"
                      size="xs"
                      color="error"
                      variant="ghost"
                      icon="i-lucide-trash-2"
                      @click="removeYamlEntry(idx)"
                    />
                  </div>
                  <UTextarea
                    v-model="file.content"
                    :rows="8"
                    variant="none"
                    class="w-full p-2 font-mono text-xs"
                    placeholder="PackageIdentifier: Contoso.MyApp"
                  />
                </div>

                <UFormField :label="t('publish.blobSha256')">
                  <UInput
                    v-model="yamlBoundBlobSha256"
                    :placeholder="t('publish.yamlBlobPlaceholder')"
                    class="w-full font-mono"
                  />
                </UFormField>

                <div
                  class="flex flex-wrap items-center justify-between gap-4 border-t border-default pt-4"
                >
                  <USwitch
                    v-model="yamlPublishImmediately"
                    :label="t('publish.publishImmediately')"
                  />
                  <UButton
                    type="submit"
                    :loading="submitting"
                    :disabled="!selectedFeedSlug"
                    icon="i-lucide-file-up"
                  >
                    {{ t("publish.importYaml") }}
                  </UButton>
                </div>
              </form>
            </UCard>
          </Transition>
        </div>
      </template>
    </UDashboardPanel>
  </div>
</template>
