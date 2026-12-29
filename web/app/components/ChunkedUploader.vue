<script setup lang="ts">
import {
  apiClient,
  copyToClipboard,
  formatApiError,
  formatBytes,
} from "~/api/client";
import type { components } from "~/api/schema";

export type CompletedUpload = components["schemas"]["CompleteUploadResult"];

const props = defineProps<{
  feedId: string;
  title?: string;
  hint?: string;
  accept?: string;
  buttonLabel?: string;
}>();

const emit = defineEmits<{
  completed: [result: CompletedUpload];
}>();

const { t } = useI18n();
const toast = useToast();
const CHUNK_SIZE = 8 * 1024 * 1024; // 8 MiB resumable chunks

const fileInput = useTemplateRef<HTMLInputElement>("fileInput");
const isDragging = ref(false);
const uploading = ref(false);
const activeUploadId = ref<string | null>(null);
const aborted = ref(false);
let abortController: AbortController | null = null;
const currentChunk = ref(0);
const totalChunks = ref(0);
const uploadedBytes = ref(0);
const totalBytes = ref(0);
const errorMsg = ref<string | null>(null);
const completed = ref<CompletedUpload | null>(null);

const progressPercent = computed(() =>
  totalBytes.value > 0
    ? Math.min(100, Math.round((uploadedBytes.value / totalBytes.value) * 100))
    : 0,
);

const isDisabled = computed(() => uploading.value || !props.feedId);

function openPicker() {
  if (isDisabled.value) return;
  fileInput.value?.click();
}

async function onFileSelected(event: Event) {
  const input = event.target as HTMLInputElement;
  const file = input.files?.[0];
  if (!file) return;
  input.value = "";
  await startUpload(file);
}

function onDragOver(event: DragEvent) {
  if (isDisabled.value) return;
  if (event.dataTransfer) {
    event.dataTransfer.dropEffect = "copy";
  }
  isDragging.value = true;
}

function onDragLeave(event: DragEvent) {
  const current = event.currentTarget as HTMLElement | null;
  const related = event.relatedTarget as Node | null;
  if (current && related && current.contains(related)) return;
  isDragging.value = false;
}

async function onDrop(event: DragEvent) {
  isDragging.value = false;
  if (isDisabled.value) return;
  const file = event.dataTransfer?.files?.[0];
  if (!file) return;
  await startUpload(file);
}

async function startUpload(file: File) {
  if (!props.feedId) {
    errorMsg.value = t("publish.selectFeedFirst");
    return;
  }

  if (file.size <= 0) {
    errorMsg.value = t("publish.emptyFileError");
    return;
  }

  uploading.value = true;
  aborted.value = false;
  errorMsg.value = null;
  completed.value = null;
  uploadedBytes.value = 0;
  totalBytes.value = file.size;

  let sessionIdToCleanup: string | null = null;
  try {
    const { data: init, error: initErr } = await apiClient.POST(
      "/api/v1/uploads/init",
      {
        body: {
          feedId: props.feedId,
          fileName: file.name,
          contentType: file.type || "application/octet-stream",
          expectedSizeBytes: file.size,
        },
      },
    );

    if (initErr || !init) {
      errorMsg.value = formatApiError(initErr);
      return;
    }

    activeUploadId.value = init.uploadId;
    sessionIdToCleanup = init.uploadId;
    abortController = new AbortController();
    const maxChunk = Math.max(
      1024 * 1024,
      Number(init.maxChunkSizeBytes || CHUNK_SIZE),
    );
    const minChunkForParts =
      file.size > 0 ? Math.ceil(file.size / 10_000) : CHUNK_SIZE;
    const chunkSize = Math.min(
      maxChunk,
      Math.max(CHUNK_SIZE, minChunkForParts),
    );
    const partsCount = Math.max(1, Math.ceil(file.size / chunkSize));
    totalChunks.value = partsCount;

    for (let part = 1; part <= partsCount; part++) {
      if (aborted.value) return;

      currentChunk.value = part;
      const start = (part - 1) * chunkSize;
      const end = Math.min(file.size, start + chunkSize);
      const slice = file.slice(start, end);

      await uploadPartWithRetry(
        init.uploadId,
        part,
        slice,
        abortController.signal,
      );
      uploadedBytes.value = end;
    }

    if (aborted.value) return;

    const { data: done, error: doneErr } = await apiClient.POST(
      "/api/v1/uploads/{uploadId}/complete",
      {
        params: { path: { uploadId: init.uploadId } },
        body: {},
      },
    );

    if (doneErr || !done) {
      errorMsg.value = formatApiError(doneErr);
      return;
    }

    sessionIdToCleanup = null;
    completed.value = done;
    emit("completed", done);
  } catch (err) {
    if (!aborted.value) {
      errorMsg.value =
        err instanceof Error ? err.message : t("publish.publishFailed");
    }
  } finally {
    if (sessionIdToCleanup && !aborted.value) {
      void apiClient
        .DELETE("/api/v1/uploads/{uploadId}", {
          params: { path: { uploadId: sessionIdToCleanup } },
        })
        .catch(() => {});
    }
    uploading.value = false;
    activeUploadId.value = null;
    abortController = null;
  }
}

async function uploadPartWithRetry(
  uploadId: string,
  partNumber: number,
  chunk: Blob,
  signal: AbortSignal,
): Promise<void> {
  let attempt = 0;
  while (attempt < 3) {
    if (signal.aborted) return;
    attempt++;
    let response: Response;
    try {
      response = await fetch(
        `/api/v1/uploads/${encodeURIComponent(uploadId)}/parts/${partNumber}`,
        {
          method: "PUT",
          credentials: "include",
          headers: { "Content-Type": "application/octet-stream" },
          body: chunk,
          signal,
        },
      );
    } catch (err) {
      if (signal.aborted) return;
      if (attempt >= 3) throw err;
      await new Promise((resolve) => setTimeout(resolve, 600 * attempt));
      continue;
    }

    if (response.ok) return;

    if (attempt >= 3 || response.status < 500) {
      let msg = `Part ${partNumber} failed (HTTP ${response.status})`;
      try {
        const body = await response.json();
        msg = formatApiError(body, msg);
      } catch {
        // Use HTTP status fallback
      }
      throw new Error(msg);
    }

    await new Promise((resolve) => setTimeout(resolve, 600 * attempt));
  }
}

async function cancelUpload() {
  aborted.value = true;
  abortController?.abort();
  const id = activeUploadId.value;
  if (id) {
    await apiClient.DELETE("/api/v1/uploads/{uploadId}", {
      params: { path: { uploadId: id } },
    });
  }
  uploading.value = false;
  activeUploadId.value = null;
  abortController = null;
}

async function copyHash(value: string) {
  const ok = await copyToClipboard(value);
  toast.add({
    title: ok
      ? t("common.copiedToClipboard")
      : t("common.clipboardUnavailable"),
    icon: ok ? "i-lucide-check" : "i-lucide-circle-alert",
    color: ok ? "success" : "warning",
  });
}
</script>

<template>
  <div class="space-y-3">
    <input
      ref="fileInput"
      type="file"
      :accept="props.accept"
      class="sr-only"
      :disabled="isDisabled"
      @change="onFileSelected"
    />

    <div
      class="rounded-xl border border-dashed p-5 transition-colors duration-150"
      :class="[
        isDragging
          ? 'border-primary bg-primary/5'
          : 'border-accented bg-muted/40 hover:border-primary/50',
        isDisabled ? 'cursor-not-allowed opacity-60' : 'cursor-pointer',
      ]"
      role="button"
      tabindex="0"
      @click="openPicker"
      @keydown.enter.prevent="openPicker"
      @keydown.space.prevent="openPicker"
      @dragenter.prevent="onDragOver"
      @dragover.prevent="onDragOver"
      @dragleave.prevent="onDragLeave"
      @drop.prevent="onDrop"
    >
      <div class="flex flex-wrap items-center justify-between gap-4">
        <div class="flex items-center gap-3">
          <span
            class="flex size-10 shrink-0 items-center justify-center rounded-lg bg-accented text-muted"
          >
            <UIcon name="i-lucide-upload-cloud" class="size-5" />
          </span>
          <div>
            <div class="text-sm font-medium text-highlighted">
              {{ props.title || t("publish.dropTitle") }}
            </div>
            <div class="mt-0.5 text-xs text-muted">
              {{ props.hint || t("publish.dropHint") }}
            </div>
          </div>
        </div>

        <UButton
          type="button"
          size="sm"
          variant="soft"
          color="neutral"
          icon="i-lucide-folder-open"
          :disabled="isDisabled"
          @click.stop="openPicker"
        >
          {{ props.buttonLabel || t("common.upload") }}
        </UButton>
      </div>
    </div>

    <div
      v-if="uploading"
      class="space-y-2.5 rounded-lg border border-default bg-elevated p-4"
    >
      <div class="flex items-center justify-between gap-4 text-xs">
        <span class="text-muted">
          {{
            t("publish.uploadingChunk", {
              current: currentChunk,
              total: totalChunks,
            })
          }}
        </span>
        <span class="font-mono text-highlighted tabular-nums">
          {{ formatBytes(uploadedBytes) }} / {{ formatBytes(totalBytes) }} ({{
            progressPercent
          }}%)
        </span>
      </div>
      <UProgress :model-value="progressPercent" />
      <div class="flex justify-end">
        <UButton
          type="button"
          size="xs"
          color="error"
          variant="ghost"
          icon="i-lucide-x"
          @click="cancelUpload"
        >
          {{ t("publish.abortUpload") }}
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

    <div
      v-if="completed"
      class="space-y-2 rounded-lg border border-default bg-elevated p-4 text-xs"
    >
      <div class="flex flex-wrap items-center justify-between gap-2">
        <div class="flex items-center gap-2">
          <StatusDot tone="success" :label="t('publish.uploadComplete')" />
          <span class="font-medium text-highlighted">
            {{ completed.fileName }}
          </span>
          <span class="font-mono text-muted tabular-nums">
            {{ formatBytes(completed.sizeBytes) }}
          </span>
        </div>
        <StatusDot
          v-if="completed.deduplicated"
          tone="primary"
          :label="t('publish.deduplicatedBadge')"
        />
      </div>

      <div class="flex items-center justify-between gap-2 pt-1">
        <span class="truncate font-mono text-muted">
          SHA-256: {{ completed.sha256 }}
        </span>
        <UButton
          type="button"
          size="xs"
          variant="ghost"
          color="neutral"
          icon="i-lucide-copy"
          @click="copyHash(completed.sha256)"
        />
      </div>
      <div class="flex items-center justify-between gap-2">
        <span class="truncate font-mono text-muted">
          SHA-512: {{ completed.sha512 }}
        </span>
        <UButton
          type="button"
          size="xs"
          variant="ghost"
          color="neutral"
          icon="i-lucide-copy"
          @click="copyHash(completed.sha512)"
        />
      </div>
    </div>
  </div>
</template>
