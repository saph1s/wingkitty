<script setup lang="ts">
import {
  apiClient,
  formatApiError,
  formatDateTime,
  formatNumber,
} from "~/api/client";
import type { components } from "~/api/schema";
import { useAuthStore } from "~/stores/auth";

type PendingApprovalItem = components["schemas"]["PendingApprovalItemDto"];
type ApprovalReviewDetail = components["schemas"]["ApprovalReviewDetailDto"];

const { t, locale } = useI18n();
const auth = useAuthStore();
const toast = useToast();

useHead(() => ({
  title: t("approvals.title"),
}));

const items = ref<PendingApprovalItem[]>([]);
const loading = ref(true);
const errorMsg = ref<string | null>(null);

const selectedKey = ref<string | null>(null);
const review = ref<ApprovalReviewDetail | null>(null);
const loadingReview = ref(false);
const mutating = ref(false);

const approveComment = ref("");
const rejectOpen = ref(false);
const rejectComment = ref("");
const rejectError = ref<string | null>(null);

const isSelfSubmission = computed(() => {
  if (!review.value) return false;
  return (
    review.value.summary.requireFourEyesApproval &&
    Boolean(review.value.summary.createdByUserId) &&
    review.value.summary.createdByUserId === auth.session?.userId
  );
});

const previousManifestJson = computed(() =>
  review.value?.previousPublishedManifest
    ? JSON.stringify(review.value.previousPublishedManifest, null, 2)
    : "",
);

const pendingManifestJson = computed(() =>
  review.value?.pendingVersion.manifest
    ? JSON.stringify(review.value.pendingVersion.manifest, null, 2)
    : "",
);

function itemKey(item: PendingApprovalItem) {
  return `${item.feedSlug}::${item.packageIdentifier}::${item.version}`;
}

async function loadQueue() {
  loading.value = true;
  errorMsg.value = null;
  try {
    const { data, error } = await apiClient.GET("/api/v1/approvals");
    if (error) {
      errorMsg.value = formatApiError(error);
      return;
    }
    items.value = data ?? [];
    if (items.value.length > 0) {
      const stillExists = items.value.find(
        (i) => itemKey(i) === selectedKey.value,
      );
      await selectItem(stillExists ?? items.value[0]!);
    } else {
      selectedKey.value = null;
      review.value = null;
    }
  } finally {
    loading.value = false;
  }
}

async function selectItem(item: PendingApprovalItem) {
  selectedKey.value = itemKey(item);
  loadingReview.value = true;
  errorMsg.value = null;
  approveComment.value = "";
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/approvals/{feedSlug}/{packageIdentifier}/{version}",
      {
        params: {
          path: {
            feedSlug: item.feedSlug,
            packageIdentifier: item.packageIdentifier,
            version: item.version,
          },
        },
      },
    );
    if (error || !data) {
      errorMsg.value = formatApiError(error);
      review.value = null;
      return;
    }
    review.value = data;
  } finally {
    loadingReview.value = false;
  }
}

async function handleApprove() {
  if (!review.value) return;
  const s = review.value.summary;
  mutating.value = true;
  errorMsg.value = null;
  try {
    const { error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}/status",
      {
        params: {
          path: {
            feedSlug: s.feedSlug,
            packageIdentifier: s.packageIdentifier,
            version: s.version,
          },
        },
        body: {
          targetStatus: "Published",
          comment: approveComment.value.trim() || null,
        },
      },
    );
    if (error) {
      errorMsg.value = formatApiError(error);
      return;
    }
    toast.add({
      title: t("approvals.approvedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
    await loadQueue();
  } finally {
    mutating.value = false;
  }
}

function openRejectModal() {
  rejectComment.value = "";
  rejectError.value = null;
  rejectOpen.value = true;
}

async function handleReject() {
  if (!review.value || !rejectComment.value.trim()) return;
  const s = review.value.summary;
  mutating.value = true;
  rejectError.value = null;
  try {
    const { error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}/reject",
      {
        params: {
          path: {
            feedSlug: s.feedSlug,
            packageIdentifier: s.packageIdentifier,
            version: s.version,
          },
        },
        body: { comment: rejectComment.value.trim() },
      },
    );
    if (error) {
      rejectError.value = formatApiError(error);
      return;
    }
    rejectOpen.value = false;
    toast.add({
      title: t("approvals.rejectedToast"),
      icon: "i-lucide-x-circle",
      color: "warning",
    });
    await loadQueue();
  } finally {
    mutating.value = false;
  }
}

onMounted(() => {
  void loadQueue();
});
</script>

<template>
  <div class="flex h-full min-h-0 min-w-0 flex-1">
    <UDashboardPanel id="approvals">
      <template #header>
        <UDashboardNavbar :title="t('approvals.title')">
          <template #leading>
            <UDashboardSidebarCollapse />
          </template>

          <template #trailing>
            <USkeleton v-if="loading" class="h-4 w-6" />
            <span v-else class="font-mono text-xs text-muted tabular-nums">
              {{ formatNumber(items.length, locale) }}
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
              @click="loadQueue"
            />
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
            v-if="loading && items.length === 0"
            class="grid gap-6 lg:grid-cols-12"
            aria-busy="true"
          >
            <UCard class="lg:col-span-4 lg:self-start">
              <div class="space-y-3">
                <USkeleton v-for="i in 4" :key="i" class="h-16 w-full" />
              </div>
            </UCard>
            <UCard class="lg:col-span-8">
              <div class="space-y-4">
                <USkeleton class="h-6 w-56" />
                <USkeleton class="h-32 w-full" />
                <USkeleton class="h-48 w-full" />
              </div>
            </UCard>
          </div>

          <UEmpty
            v-else-if="items.length === 0"
            icon="i-lucide-clipboard-check"
            :title="t('approvals.emptyTitle')"
            :description="t('approvals.emptyDesc')"
            class="py-16"
          />

          <div v-else class="grid gap-6 lg:grid-cols-12">
            <!-- Left Queue List -->
            <UCard
              :title="t('approvals.pendingList')"
              class="lg:col-span-4 lg:self-start"
              :ui="{ body: 'p-2' }"
            >
              <div class="space-y-1">
                <button
                  v-for="item in items"
                  :key="item.versionId"
                  type="button"
                  class="flex w-full flex-col gap-1.5 rounded-lg p-3 text-left transition-colors"
                  :class="
                    selectedKey === itemKey(item)
                      ? 'bg-accented text-highlighted ring-1 ring-inset ring-primary/40'
                      : 'text-default hover:bg-muted'
                  "
                  @click="selectItem(item)"
                >
                  <div class="flex items-center justify-between gap-2">
                    <span class="truncate text-sm font-medium">
                      {{ item.packageName }}
                    </span>
                    <span
                      class="shrink-0 font-mono text-xs text-primary tabular-nums"
                    >
                      v{{ item.version }}
                    </span>
                  </div>
                  <div
                    class="flex flex-wrap items-center gap-2 font-mono text-xs text-muted"
                  >
                    <span>{{ item.feedSlug }}</span>
                    <span class="text-dimmed">·</span>
                    <span class="truncate">{{ item.packageIdentifier }}</span>
                  </div>
                  <div class="flex items-center justify-between gap-2 text-xs">
                    <span class="text-muted">
                      {{
                        item.createdByUsername ?? t("approvals.ciTokenActor")
                      }}
                    </span>
                    <StatusDot
                      :tone="
                        item.allSignaturesValid
                          ? 'success'
                          : item.allInstallersSigned
                            ? 'error'
                            : 'warning'
                      "
                      :label="
                        item.allSignaturesValid
                          ? t('packages.authSignedValid')
                          : item.allInstallersSigned
                            ? t('packages.authSignedInvalid')
                            : t('packages.authUnsigned')
                      "
                    />
                  </div>
                </button>
              </div>
            </UCard>

            <!-- Right Review Detail -->
            <div class="space-y-6 lg:col-span-8">
              <UCard v-if="loadingReview" aria-busy="true">
                <div class="space-y-4">
                  <USkeleton class="h-6 w-64" />
                  <USkeleton class="h-24 w-full" />
                  <USkeleton class="h-56 w-full" />
                </div>
              </UCard>

              <template v-else-if="review">
                <UCard>
                  <template #header>
                    <div
                      class="flex flex-wrap items-start justify-between gap-4"
                    >
                      <div class="space-y-1">
                        <div class="flex items-center gap-2">
                          <h2 class="text-base font-medium text-highlighted">
                            {{ review.summary.packageName }}
                          </h2>
                          <span
                            class="rounded-md bg-accented px-2 py-0.5 font-mono text-xs text-primary tabular-nums"
                          >
                            v{{ review.summary.version }}
                          </span>
                        </div>
                        <div
                          class="flex flex-wrap items-center gap-2 font-mono text-xs text-muted"
                        >
                          <span>{{ review.summary.feedSlug }}</span>
                          <span class="text-dimmed">·</span>
                          <span>{{ review.summary.packageIdentifier }}</span>
                          <span class="text-dimmed">·</span>
                          <span>
                            {{
                              formatDateTime(review.summary.createdAt, locale)
                            }}
                          </span>
                        </div>
                      </div>

                      <div class="flex items-center gap-2">
                        <UButton
                          size="sm"
                          color="error"
                          variant="soft"
                          icon="i-lucide-x"
                          :disabled="mutating"
                          @click="openRejectModal"
                        >
                          {{ t("approvals.reject") }}
                        </UButton>
                        <UButton
                          size="sm"
                          :color="isSelfSubmission ? 'neutral' : 'success'"
                          :variant="isSelfSubmission ? 'soft' : 'solid'"
                          icon="i-lucide-check"
                          :loading="mutating"
                          :disabled="isSelfSubmission"
                          @click="handleApprove"
                        >
                          {{ t("approvals.approve") }}
                        </UButton>
                      </div>
                    </div>
                  </template>

                  <div class="space-y-4">
                    <UAlert
                      v-if="isSelfSubmission"
                      color="warning"
                      variant="subtle"
                      icon="i-lucide-shield-alert"
                      :description="t('approvals.fourEyesSelfWarning')"
                    />

                    <!-- Installers & Authenticode Summary -->
                    <div class="space-y-2">
                      <h3 class="text-xs font-medium text-muted">
                        {{ t("packages.installers") }}
                      </h3>
                      <div class="space-y-2">
                        <div
                          v-for="inst in review.pendingVersion.installers"
                          :key="inst.id"
                          class="rounded-lg border border-default bg-muted/40 p-3 text-xs"
                        >
                          <div
                            class="flex flex-wrap items-center justify-between gap-2"
                          >
                            <span
                              class="font-mono font-medium text-highlighted"
                            >
                              {{ inst.architecture }} · {{ inst.installerType }}
                              <span v-if="inst.nestedInstallerType">
                                ({{ inst.nestedInstallerType }})
                              </span>
                            </span>
                            <StatusDot
                              :tone="
                                inst.authenticode?.isSigned
                                  ? inst.authenticode.isCryptographicallyValid
                                    ? 'success'
                                    : 'error'
                                  : 'warning'
                              "
                              :label="
                                inst.authenticode?.isSigned
                                  ? inst.authenticode.isCryptographicallyValid
                                    ? t('packages.authSignedValid')
                                    : t('packages.authSignedInvalid')
                                  : t('packages.authUnsigned')
                              "
                            />
                          </div>
                          <div
                            v-if="inst.authenticode?.isSigned"
                            class="mt-2 space-y-1 font-mono text-muted"
                          >
                            <div v-if="inst.authenticode.subject">
                              {{ t("packages.authSubject") }}:
                              {{ inst.authenticode.subject }}
                            </div>
                            <div v-if="inst.authenticode.thumbprint">
                              {{ t("packages.authThumbprint") }}:
                              {{ inst.authenticode.thumbprint }}
                            </div>
                            <div class="flex flex-wrap gap-3">
                              <span v-if="inst.authenticode.digestAlgorithm">
                                {{ inst.authenticode.digestAlgorithm }}
                              </span>
                              <span v-if="inst.authenticode.isPostQuantum">
                                PQC
                              </span>
                              <span v-if="inst.authenticode.notAfter">
                                {{ t("packages.authExpires") }}:
                                {{
                                  formatDateTime(
                                    inst.authenticode.notAfter,
                                    locale,
                                  )
                                }}
                              </span>
                            </div>
                          </div>
                        </div>
                      </div>
                    </div>

                    <!-- Optional Approval Note -->
                    <UFormField :label="t('approvals.reviewComment')">
                      <UInput
                        v-model="approveComment"
                        :placeholder="t('approvals.reviewCommentPlaceholder')"
                        class="w-full"
                      />
                    </UFormField>
                  </div>
                </UCard>

                <!-- Manifest Diff -->
                <UCard :title="t('approvals.manifestDiffTitle')">
                  <ManifestDiffViewer
                    :left-title="
                      review.previousPublishedVersion
                        ? `v${review.previousPublishedVersion} (${t('packages.statusPublished')})`
                        : t('approvals.firstVersion')
                    "
                    :right-title="`v${review.summary.version} (${t('packages.statusPendingApproval')})`"
                    :left-text="previousManifestJson"
                    :right-text="pendingManifestJson"
                  />
                </UCard>

                <!-- Approval Audit Trail -->
                <UCard
                  v-if="review.history.length > 0"
                  :title="t('approvals.historyTitle')"
                >
                  <div class="space-y-2 text-xs">
                    <div
                      v-for="entry in review.history"
                      :key="entry.id"
                      class="flex flex-wrap items-center justify-between gap-2 border-b border-default pb-2 last:border-b-0 last:pb-0"
                    >
                      <div>
                        <span class="font-medium text-highlighted">
                          {{ entry.decision }}
                        </span>
                        <span class="mx-1.5 text-dimmed">·</span>
                        <span class="font-mono text-muted">
                          {{ entry.reviewerUsername ?? entry.reviewerUserId }}
                        </span>
                        <p v-if="entry.comment" class="mt-0.5 text-muted">
                          {{ entry.comment }}
                        </p>
                      </div>
                      <span class="font-mono text-muted tabular-nums">
                        {{ formatDateTime(entry.createdAt, locale) }}
                      </span>
                    </div>
                  </div>
                </UCard>
              </template>
            </div>
          </div>
        </div>

        <!-- Reject Modal -->
        <UModal
          v-model:open="rejectOpen"
          :title="t('approvals.rejectTitle')"
          :ui="{ content: 'sm:max-w-md' }"
        >
          <template #body>
            <form
              id="reject-version-form"
              class="space-y-4"
              @submit.prevent="handleReject"
            >
              <UAlert
                v-if="rejectError"
                color="error"
                variant="subtle"
                icon="i-lucide-circle-alert"
                :description="rejectError"
              />
              <UFormField :label="t('approvals.rejectReason')" required>
                <UTextarea
                  v-model="rejectComment"
                  :rows="3"
                  required
                  autofocus
                  class="w-full"
                />
              </UFormField>
            </form>
          </template>

          <template #footer>
            <UButton
              variant="ghost"
              color="neutral"
              :disabled="mutating"
              @click="rejectOpen = false"
            >
              {{ t("common.cancel") }}
            </UButton>
            <UButton
              type="submit"
              form="reject-version-form"
              color="error"
              :loading="mutating"
            >
              {{ t("approvals.reject") }}
            </UButton>
          </template>
        </UModal>
      </template>
    </UDashboardPanel>
  </div>
</template>
