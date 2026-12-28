<script setup lang="ts">
import { apiClient, formatApiError, formatNumber } from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type FeedSummary = components["schemas"]["FeedSummaryDto"];
type FeedTopology = components["schemas"]["FeedTopologyDto"];
type FeedType = components["schemas"]["FeedType"];
type FeedAuthMode = components["schemas"]["FeedAuthMode"];
type DeliveryMode = components["schemas"]["DeliveryMode"];

const { t, locale } = useI18n();
const auth = useAuthStore();
const toast = useToast();

useHead(() => ({
  title: t("feeds.title"),
}));

const feeds = ref<FeedSummary[]>([]);
const topology = ref<FeedTopology | null>(null);
const loading = ref(true);
const errorMsg = ref<string | null>(null);

const createOpen = ref(false);
const creating = ref(false);
const createError = ref<string | null>(null);

const form = reactive({
  slug: "",
  displayName: "",
  description: "",
  feedType: "Hosted" as FeedType,
  authMode: "UrlToken" as FeedAuthMode,
  deliveryMode: "Inherit" as DeliveryMode,
  allowAnonymousCatalog: false,
  requireAuthenticode: false,
  requireFourEyesApproval: false,
  isImmutable: false,
  allowedCidrsText: "",
  allowedThumbprintsText: "",
});

const feedTypeOptions = computed<Array<{ label: string; value: FeedType }>>(
  () => [
    { label: t("feeds.typeHosted"), value: "Hosted" },
    { label: t("feeds.typeMirror"), value: "Mirror" },
    { label: t("feeds.typeVirtual"), value: "Virtual" },
  ],
);
const authModeOptions: FeedAuthMode[] = [
  "UrlToken",
  "HeaderToken",
  "InternalPublic",
  "EntraId",
];
const deliveryModeOptions: DeliveryMode[] = [
  "Inherit",
  "Proxied",
  "DirectPresigned",
  "CdnRedirect",
];

function feedTypeLabel(type: FeedType) {
  if (type === "Virtual") return t("feeds.typeVirtual");
  if (type === "Mirror") return t("feeds.typeMirror");
  return t("feeds.typeHosted");
}

function resetCreateForm() {
  form.slug = "";
  form.displayName = "";
  form.description = "";
  form.feedType = "Hosted";
  form.authMode = "UrlToken";
  form.deliveryMode = "Inherit";
  form.allowAnonymousCatalog = false;
  form.requireAuthenticode = false;
  form.requireFourEyesApproval = false;
  form.isImmutable = false;
  form.allowedCidrsText = "";
  form.allowedThumbprintsText = "";
}

onMounted(async () => {
  await auth.fetchSession();
  await loadFeeds();
});

async function loadFeeds() {
  loading.value = true;
  errorMsg.value = null;
  try {
    const [feedsRes, topoRes] = await Promise.all([
      apiClient.GET("/api/v1/feeds"),
      apiClient.GET("/api/v1/feeds/topology"),
    ]);
    if (!feedsRes.response.ok) {
      errorMsg.value = formatApiError(
        (feedsRes as { error?: unknown }).error,
        t("feeds.loadFailed"),
      );
      return;
    }
    feeds.value = feedsRes.data ?? [];
    topology.value = topoRes.data ?? null;
  } finally {
    loading.value = false;
  }
}

function openCreateModal() {
  createError.value = null;
  resetCreateForm();
  createOpen.value = true;
}

async function handleCreateFeed() {
  creating.value = true;
  createError.value = null;
  try {
    const isVirtual = form.feedType === "Virtual";
    const cidrs = form.allowedCidrsText
      .split(/[\n,]/)
      .map((s) => s.trim())
      .filter(Boolean);
    const thumbprints = isVirtual
      ? []
      : form.allowedThumbprintsText
          .split(/[\n,]/)
          .map((s) => s.trim())
          .filter(Boolean);

    const { error } = await apiClient.POST("/api/v1/feeds", {
      body: {
        slug: form.slug.trim(),
        displayName: form.displayName.trim(),
        description: form.description.trim() || null,
        feedType: form.feedType,
        authMode: form.authMode,
        deliveryMode: isVirtual ? "Inherit" : form.deliveryMode,
        allowAnonymousCatalog: form.allowAnonymousCatalog,
        requireAuthenticode: isVirtual ? false : form.requireAuthenticode,
        requireFourEyesApproval: isVirtual
          ? false
          : form.requireFourEyesApproval,
        isImmutable: isVirtual ? false : form.isImmutable,
        allowedCidrs: cidrs.length > 0 ? cidrs : null,
        allowedAuthenticodeThumbprints:
          thumbprints.length > 0 ? thumbprints : null,
      },
    });

    if (error) {
      createError.value = formatApiError(error);
      return;
    }

    createOpen.value = false;
    resetCreateForm();
    toast.add({
      title: t("feeds.feedCreated"),
      icon: "i-lucide-check",
      color: "success",
    });
    auth.notifyFeedsChanged();
    await loadFeeds();
  } finally {
    creating.value = false;
  }
}
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="feeds">
      <template #header>
        <UDashboardNavbar :title="t('feeds.title')">
          <template #leading>
            <UDashboardSidebarCollapse />
          </template>

          <template #trailing>
            <USkeleton v-if="loading && feeds.length === 0" class="h-4 w-6" />
            <span v-else class="font-mono text-xs text-muted tabular-nums">
              {{ formatNumber(feeds.length, locale) }}
            </span>
          </template>

          <template #right>
            <UButton
              size="sm"
              variant="ghost"
              color="neutral"
              icon="i-lucide-refresh-cw"
              :loading="loading"
              :aria-label="t('common.refresh')"
              @click="loadFeeds"
            />
            <UButton
              v-if="auth.canCreateFeed"
              size="sm"
              icon="i-lucide-plus"
              @click="openCreateModal"
            >
              {{ t("feeds.createFeed") }}
            </UButton>
          </template>
        </UDashboardNavbar>
      </template>

      <template #body>
        <div class="mx-auto w-full max-w-7xl space-y-6">
          <UAlert
            v-if="errorMsg"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="errorMsg"
          />

          <div
            v-if="loading && feeds.length === 0"
            class="grid gap-4 md:grid-cols-2 xl:grid-cols-3"
            aria-busy="true"
          >
            <UCard v-for="i in 3" :key="i">
              <div class="flex h-full flex-col justify-between gap-4">
                <div class="space-y-3">
                  <div class="flex items-start justify-between gap-3">
                    <div class="space-y-1.5">
                      <USkeleton class="h-4 w-36" />
                      <USkeleton class="h-3 w-28" />
                    </div>
                    <USkeleton class="h-5 w-14 rounded-md" />
                  </div>
                  <div class="space-y-1.5">
                    <USkeleton class="h-3.5 w-full" />
                    <USkeleton class="h-3.5 w-3/4" />
                  </div>
                  <USkeleton class="h-3 w-44" />
                </div>
                <div
                  class="flex items-center justify-between border-t border-default pt-3"
                >
                  <USkeleton class="h-3.5 w-20" />
                  <USkeleton class="h-3.5 w-20" />
                </div>
              </div>
            </UCard>
          </div>

          <UEmpty
            v-else-if="feeds.length === 0"
            icon="i-lucide-layers"
            :title="t('feeds.emptyFeedsTitle')"
            :description="t('feeds.emptyFeedsDesc')"
            :actions="
              auth.canCreateFeed
                ? [
                    {
                      label: t('feeds.createFeed'),
                      icon: 'i-lucide-plus',
                      onClick: openCreateModal,
                    },
                  ]
                : undefined
            "
          />

          <div v-else class="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
            <NuxtLink
              v-for="feed in feeds"
              :key="feed.id"
              :to="`/feeds/${feed.slug}`"
              class="group block rounded-xl focus-visible:outline-none"
            >
              <UCard
                class="h-full transition-colors duration-150 group-hover:ring-primary/50"
              >
                <div class="flex h-full flex-col justify-between gap-4">
                  <div class="space-y-3">
                    <div class="flex items-start justify-between gap-3">
                      <div class="min-w-0">
                        <div
                          class="truncate text-sm font-medium text-highlighted transition-colors group-hover:text-primary"
                        >
                          {{ feed.displayName }}
                        </div>
                        <div
                          class="mt-0.5 truncate font-mono text-xs text-muted"
                        >
                          /s/{{ feed.slug }}/api
                        </div>
                      </div>
                      <span
                        class="shrink-0 rounded-md bg-accented px-2 py-0.5 font-mono text-xs text-toned"
                      >
                        {{ feedTypeLabel(feed.feedType) }}
                      </span>
                    </div>

                    <p
                      v-if="feed.description"
                      class="line-clamp-2 text-xs text-muted"
                    >
                      {{ feed.description }}
                    </p>

                    <div
                      class="flex flex-wrap items-center gap-x-3 gap-y-1.5 text-xs text-muted"
                    >
                      <span class="font-mono">{{ feed.authMode }}</span>
                      <template v-if="feed.feedType !== 'Virtual'">
                        <span class="text-dimmed">·</span>
                        <span class="font-mono">{{ feed.deliveryMode }}</span>
                      </template>
                      <template v-if="feed.allowAnonymousCatalog">
                        <span class="text-dimmed">·</span>
                        <StatusDot
                          tone="primary"
                          :label="t('feeds.publicCatalogTag')"
                        />
                      </template>
                      <template v-if="feed.requireFourEyesApproval">
                        <span class="text-dimmed">·</span>
                        <StatusDot
                          tone="warning"
                          :label="t('feeds.fourEyesTag')"
                        />
                      </template>
                      <template v-if="feed.requireAuthenticode">
                        <span class="text-dimmed">·</span>
                        <StatusDot
                          tone="success"
                          :label="t('feeds.authenticodeTag')"
                        />
                      </template>
                      <template v-if="feed.isImmutable">
                        <span class="text-dimmed">·</span>
                        <StatusDot
                          tone="primary"
                          :label="t('feeds.immutableTag')"
                        />
                      </template>
                    </div>
                  </div>

                  <div
                    class="flex items-center justify-between border-t border-default pt-3 text-xs"
                  >
                    <span class="text-muted">
                      {{ t("feeds.packagesCount") }}
                      <span
                        class="ms-1 font-mono font-medium text-highlighted tabular-nums"
                      >
                        {{ formatNumber(feed.packageCount, locale) }}
                      </span>
                    </span>
                    <span class="text-muted">
                      {{ t("feeds.versionsCount") }}
                      <span
                        class="ms-1 font-mono font-medium text-highlighted tabular-nums"
                      >
                        {{ formatNumber(feed.publishedVersionCount, locale) }}
                      </span>
                    </span>
                  </div>
                </div>
              </UCard>
            </NuxtLink>
          </div>

          <UCard
            v-if="topology && topology.edges.length > 0"
            :title="t('feeds.topologyTitle')"
            :description="t('feeds.topologyDesc')"
          >
            <FeedTopologyGraph :topology="topology" />
          </UCard>
        </div>

        <UModal
          v-model:open="createOpen"
          :title="t('feeds.createFeed')"
          :ui="{ content: 'sm:max-w-xl' }"
        >
          <template #body>
            <form
              id="create-feed-form"
              class="space-y-4"
              @submit.prevent="handleCreateFeed"
            >
              <UAlert
                v-if="createError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="createError"
              />

              <div class="grid gap-4 sm:grid-cols-2">
                <UFormField
                  :label="t('feeds.slug')"
                  :help="t('feeds.slugHint')"
                  required
                >
                  <UInput
                    v-model="form.slug"
                    placeholder="corp-prod"
                    required
                    class="w-full font-mono"
                  />
                </UFormField>

                <UFormField :label="t('feeds.displayName')" required>
                  <UInput
                    v-model="form.displayName"
                    placeholder="Corporate Production"
                    required
                    class="w-full"
                  />
                </UFormField>
              </div>

              <UFormField :label="t('common.description')">
                <UTextarea
                  v-model="form.description"
                  :rows="2"
                  class="w-full"
                />
              </UFormField>

              <div
                class="grid gap-4"
                :class="
                  form.feedType === 'Virtual'
                    ? 'sm:grid-cols-2'
                    : 'sm:grid-cols-3'
                "
              >
                <UFormField :label="t('feeds.feedType')">
                  <USelect
                    v-model="form.feedType"
                    :items="feedTypeOptions"
                    value-key="value"
                    class="w-full"
                  />
                </UFormField>

                <UFormField :label="t('feeds.authMode')">
                  <USelect
                    v-model="form.authMode"
                    :items="authModeOptions"
                    class="w-full"
                  />
                </UFormField>

                <UFormField
                  v-if="form.feedType !== 'Virtual'"
                  :label="t('feeds.deliveryMode')"
                >
                  <USelect
                    v-model="form.deliveryMode"
                    :items="deliveryModeOptions"
                    class="w-full"
                  />
                </UFormField>
              </div>

              <div
                class="space-y-3 rounded-lg border border-default bg-muted/40 p-4"
              >
                <USwitch
                  v-model="form.allowAnonymousCatalog"
                  :label="t('feeds.allowAnonymousCatalog')"
                />
                <template v-if="form.feedType !== 'Virtual'">
                  <USwitch
                    v-model="form.requireFourEyesApproval"
                    :label="t('feeds.requireFourEyes')"
                  />
                  <USwitch
                    v-model="form.requireAuthenticode"
                    :label="t('feeds.requireAuthenticode')"
                  />
                  <USwitch
                    v-model="form.isImmutable"
                    :label="t('feeds.isImmutable')"
                  />
                </template>
              </div>

              <UFormField
                v-if="form.feedType !== 'Virtual' && form.requireAuthenticode"
                :label="t('feeds.allowedThumbprints')"
                :help="t('feeds.allowedThumbprintsHint')"
              >
                <UTextarea
                  v-model="form.allowedThumbprintsText"
                  :rows="2"
                  class="w-full font-mono"
                />
              </UFormField>

              <UFormField :label="t('feeds.allowedCidrs')">
                <UTextarea
                  v-model="form.allowedCidrsText"
                  placeholder="10.0.0.0/8&#10;192.168.10.0/24"
                  :rows="2"
                  class="w-full font-mono"
                />
              </UFormField>
            </form>
          </template>

          <template #footer>
            <UButton
              variant="ghost"
              color="neutral"
              :disabled="creating"
              @click="createOpen = false"
            >
              {{ t("common.cancel") }}
            </UButton>
            <UButton type="submit" form="create-feed-form" :loading="creating">
              {{ t("common.create") }}
            </UButton>
          </template>
        </UModal>
      </template>
    </UDashboardPanel>
  </div>
</template>
