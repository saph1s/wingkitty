<script setup lang="ts">
import { apiClient, formatApiError } from "~/api/client";
import type { components } from "~/api/schema";

type CorporateOverlaySpec = components["schemas"]["CorporateOverlaySpec"];
type CorporateOverlayPreview =
  components["schemas"]["CorporateOverlayPreviewResult"];
type ExpectedReturnCode = components["schemas"]["ExpectedReturnCode"];

interface ReturnCodeRow {
  uid: number;
  code: string;
  response: string;
  url: string;
}

const props = defineProps<{
  feedSlug: string;
  packageIdentifier: string;
  selectedVersion: string | null;
  isImmutable?: boolean;
  publishedAt?: string | null;
  canReapply?: boolean;
}>();

const emit = defineEmits<{
  reapplied: [];
}>();

const { t } = useI18n();
const toast = useToast();

const loading = ref(true);
const saving = ref(false);
const previewing = ref(false);
const reapplying = ref(false);
const deleting = ref(false);
const deleteOpen = ref(false);
const errorMsg = ref<string | null>(null);
const loadError = ref<string | null>(null);
const hasStoredOverlay = ref(false);
const savedSnapshot = ref("");
const preview = ref<CorporateOverlayPreview | null>(null);

let loadReqId = 0;
let nextRowUid = 1;

const form = reactive({
  allowedArchitecturesText: "",
  excludedArchitecturesText: "",
  allowedInstallerTypesText: "",
  excludedInstallerTypesText: "",
  allowedLocalesText: "",
  scopeOverride: "__none__",
  upgradeBehaviorOverride: "__none__",
  elevationRequirementOverride: "__none__",
  requireExplicitUpgradeOverride: "__none__",
  channelOverride: "",
  monikerOverride: "",
  installationNotesOverride: "",
  silentSwitch: "",
  silentWithProgressSwitch: "",
  interactiveSwitch: "",
  installLocationSwitch: "",
  logSwitch: "",
  upgradeSwitch: "",
  customSwitch: "",
  repairSwitch: "",
  appendCustomSwitch: false,
  replaceExpectedReturnCodes: false,
  additionalTagsText: "",
  additionalCommandsText: "",
});

const returnCodes = ref<ReturnCodeRow[]>([]);

const isBusy = computed(
  () => saving.value || previewing.value || reapplying.value || deleting.value,
);

const isImmutableLocked = computed(() =>
  Boolean(props.isImmutable && props.publishedAt),
);

const currentSnapshot = computed(() =>
  JSON.stringify({
    ...form,
    returnCodes: returnCodes.value.map(({ code, response, url }) => ({
      code,
      response,
      url,
    })),
  }),
);

const isDirty = computed(
  () => !loading.value && currentSnapshot.value !== savedSnapshot.value,
);

const reapplyDisabledReason = computed(() => {
  if (isImmutableLocked.value) return t("overlay.immutableLockedHint");
  if (isDirty.value) return t("overlay.dirtyReapplyHint");
  return undefined;
});

const scopeOptions = computed(() => [
  { label: t("overlay.noOverride"), value: "__none__" },
  { label: "machine", value: "machine" },
  { label: "user", value: "user" },
]);

const upgradeBehaviorOptions = computed(() => [
  { label: t("overlay.noOverride"), value: "__none__" },
  { label: "install", value: "install" },
  { label: "uninstallPrevious", value: "uninstallPrevious" },
  { label: "deny", value: "deny" },
]);

const elevationOptions = computed(() => [
  { label: t("overlay.noOverride"), value: "__none__" },
  { label: "elevationRequired", value: "elevationRequired" },
  { label: "elevatesSelf", value: "elevatesSelf" },
  { label: "limited", value: "limited" },
]);

const explicitUpgradeOptions = computed(() => [
  { label: t("overlay.noOverride"), value: "__none__" },
  { label: t("overlay.valueTrue"), value: "true" },
  { label: t("overlay.valueFalse"), value: "false" },
]);

const returnResponseOptions = [
  "rebootRequiredToFinish",
  "rebootRequiredForInstall",
  "rebootInitiated",
  "packageInUse",
  "packageInUseByApplication",
  "installInProgress",
  "fileInUse",
  "missingDependency",
  "diskFull",
  "insufficientMemory",
  "invalidParameter",
  "systemNotSupported",
  "contactSupport",
  "cancelledByUser",
  "alreadyInstalled",
  "downgrade",
  "blockedByPolicy",
  "systemFeatureNotEnabled",
  "noApplicableInstallers",
  "installTechnologyFailure",
];

function parseList(raw: string): string[] | null {
  const items = raw
    .split(/[\n,]/)
    .map((s) => s.trim())
    .filter(Boolean);
  return items.length > 0 ? items : null;
}

function isHttpUrl(raw: string): boolean {
  try {
    const parsed = new URL(raw);
    return parsed.protocol === "http:" || parsed.protocol === "https:";
  } catch {
    return false;
  }
}

function isSpecEmpty(spec: CorporateOverlaySpec): boolean {
  return (
    !spec.allowedArchitectures?.length &&
    !spec.excludedArchitectures?.length &&
    !spec.allowedInstallerTypes?.length &&
    !spec.excludedInstallerTypes?.length &&
    !spec.allowedLocales?.length &&
    !spec.scopeOverride &&
    !spec.upgradeBehaviorOverride &&
    !spec.elevationRequirementOverride &&
    spec.requireExplicitUpgradeOverride === null &&
    !spec.channelOverride &&
    !spec.monikerOverride &&
    !spec.installationNotesOverride &&
    !spec.switchOverrides &&
    !spec.appendCustomSwitch &&
    !spec.expectedReturnCodesOverride?.length &&
    !spec.replaceExpectedReturnCodes &&
    !spec.additionalTags?.length &&
    !spec.additionalCommands?.length
  );
}

function captureSnapshot() {
  savedSnapshot.value = currentSnapshot.value;
}

function populateForm(spec: CorporateOverlaySpec | null) {
  form.allowedArchitecturesText = (spec?.allowedArchitectures ?? []).join(", ");
  form.excludedArchitecturesText = (spec?.excludedArchitectures ?? []).join(
    ", ",
  );
  form.allowedInstallerTypesText = (spec?.allowedInstallerTypes ?? []).join(
    ", ",
  );
  form.excludedInstallerTypesText = (spec?.excludedInstallerTypes ?? []).join(
    ", ",
  );
  form.allowedLocalesText = (spec?.allowedLocales ?? []).join(", ");
  form.scopeOverride = spec?.scopeOverride ?? "__none__";
  form.upgradeBehaviorOverride = spec?.upgradeBehaviorOverride ?? "__none__";
  form.elevationRequirementOverride =
    spec?.elevationRequirementOverride ?? "__none__";
  form.requireExplicitUpgradeOverride =
    spec?.requireExplicitUpgradeOverride === true
      ? "true"
      : spec?.requireExplicitUpgradeOverride === false
        ? "false"
        : "__none__";
  form.channelOverride = spec?.channelOverride ?? "";
  form.monikerOverride = spec?.monikerOverride ?? "";
  form.installationNotesOverride = spec?.installationNotesOverride ?? "";
  form.silentSwitch = spec?.switchOverrides?.silent ?? "";
  form.silentWithProgressSwitch =
    spec?.switchOverrides?.silentWithProgress ?? "";
  form.interactiveSwitch = spec?.switchOverrides?.interactive ?? "";
  form.installLocationSwitch = spec?.switchOverrides?.installLocation ?? "";
  form.logSwitch = spec?.switchOverrides?.log ?? "";
  form.upgradeSwitch = spec?.switchOverrides?.upgrade ?? "";
  form.customSwitch = spec?.switchOverrides?.custom ?? "";
  form.repairSwitch = spec?.switchOverrides?.repair ?? "";
  form.appendCustomSwitch = Boolean(spec?.appendCustomSwitch);
  form.replaceExpectedReturnCodes = Boolean(spec?.replaceExpectedReturnCodes);
  form.additionalTagsText = (spec?.additionalTags ?? []).join(", ");
  form.additionalCommandsText = (spec?.additionalCommands ?? []).join(", ");
  returnCodes.value = (spec?.expectedReturnCodesOverride ?? []).map((c) => ({
    uid: nextRowUid++,
    code: String(c.installerReturnCode),
    response: c.returnResponse,
    url: c.returnResponseUrl ?? "",
  }));
  captureSnapshot();
}

function buildSpec(): CorporateOverlaySpec {
  const sw = {
    silent: form.silentSwitch.trim() || null,
    silentWithProgress: form.silentWithProgressSwitch.trim() || null,
    interactive: form.interactiveSwitch.trim() || null,
    installLocation: form.installLocationSwitch.trim() || null,
    log: form.logSwitch.trim() || null,
    upgrade: form.upgradeSwitch.trim() || null,
    custom: form.customSwitch.trim() || null,
    repair: form.repairSwitch.trim() || null,
  };
  const hasSwitches = Object.values(sw).some((v) => v !== null);

  const parsedCodes: ExpectedReturnCode[] = [];
  const seenCodes = new Set<number>();
  for (const row of returnCodes.value) {
    const trimmedCode = row.code.trim();
    if (!/^-?\d+$/.test(trimmedCode)) {
      throw new Error(
        t("overlay.invalidReturnCode", { code: trimmedCode || "—" }),
      );
    }
    const numeric = Number(trimmedCode);
    if (!Number.isSafeInteger(numeric)) {
      throw new Error(t("overlay.invalidReturnCode", { code: trimmedCode }));
    }
    if (seenCodes.has(numeric)) {
      throw new Error(t("overlay.duplicateReturnCode", { code: trimmedCode }));
    }
    const trimmedUrl = row.url.trim();
    if (trimmedUrl && !isHttpUrl(trimmedUrl)) {
      throw new Error(t("overlay.invalidReturnCodeUrl", { url: trimmedUrl }));
    }
    seenCodes.add(numeric);
    parsedCodes.push({
      installerReturnCode: numeric,
      returnResponse: row.response,
      returnResponseUrl: trimmedUrl || null,
    });
  }

  return {
    allowedArchitectures: parseList(form.allowedArchitecturesText),
    excludedArchitectures: parseList(form.excludedArchitecturesText),
    allowedInstallerTypes: parseList(form.allowedInstallerTypesText),
    excludedInstallerTypes: parseList(form.excludedInstallerTypesText),
    allowedLocales: parseList(form.allowedLocalesText),
    scopeOverride:
      form.scopeOverride === "__none__" ? null : form.scopeOverride,
    upgradeBehaviorOverride:
      form.upgradeBehaviorOverride === "__none__"
        ? null
        : form.upgradeBehaviorOverride,
    elevationRequirementOverride:
      form.elevationRequirementOverride === "__none__"
        ? null
        : form.elevationRequirementOverride,
    requireExplicitUpgradeOverride:
      form.requireExplicitUpgradeOverride === "__none__"
        ? null
        : form.requireExplicitUpgradeOverride === "true",
    channelOverride: form.channelOverride.trim() || null,
    monikerOverride: form.monikerOverride.trim() || null,
    installationNotesOverride: form.installationNotesOverride.trim() || null,
    switchOverrides: hasSwitches ? sw : null,
    appendCustomSwitch: form.appendCustomSwitch,
    expectedReturnCodesOverride: parsedCodes.length > 0 ? parsedCodes : null,
    replaceExpectedReturnCodes: form.replaceExpectedReturnCodes,
    additionalTags: parseList(form.additionalTagsText),
    additionalCommands: parseList(form.additionalCommandsText),
  };
}

function addReturnCodeRow() {
  returnCodes.value.push({
    uid: nextRowUid++,
    code: "3010",
    response: "rebootRequiredToFinish",
    url: "",
  });
}

function removeReturnCodeRow(uid: number) {
  returnCodes.value = returnCodes.value.filter((row) => row.uid !== uid);
}

async function loadOverlay() {
  const reqId = ++loadReqId;
  loading.value = true;
  errorMsg.value = null;
  loadError.value = null;
  hasStoredOverlay.value = false;
  preview.value = null;
  populateForm(null);
  try {
    const { data, error } = await apiClient.GET(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/overlay",
      {
        params: {
          path: {
            feedSlug: props.feedSlug,
            packageIdentifier: props.packageIdentifier,
          },
        },
      },
    );
    if (reqId !== loadReqId) return;
    if (error || !data) {
      loadError.value = formatApiError(error, t("overlay.loadFailed"));
      return;
    }
    hasStoredOverlay.value = Boolean(data.overlay);
    populateForm(data.overlay);
  } catch (err) {
    if (reqId !== loadReqId) return;
    loadError.value =
      err instanceof Error ? err.message : t("overlay.loadFailed");
  } finally {
    if (reqId === loadReqId) loading.value = false;
  }
}

async function handlePreview() {
  if (loadError.value) return;
  const targetFeed = props.feedSlug;
  const targetPackage = props.packageIdentifier;
  previewing.value = true;
  errorMsg.value = null;
  try {
    const overlay = buildSpec();
    const { data, error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/overlay/preview",
      {
        params: {
          path: {
            feedSlug: targetFeed,
            packageIdentifier: targetPackage,
          },
        },
        body: {
          version: props.selectedVersion ?? null,
          overlay,
        },
      },
    );
    if (
      props.feedSlug !== targetFeed ||
      props.packageIdentifier !== targetPackage
    ) {
      return;
    }
    if (error || !data) {
      errorMsg.value = formatApiError(error, t("overlay.previewFailed"));
      return;
    }
    preview.value = data;
  } catch (err) {
    if (
      props.feedSlug === targetFeed &&
      props.packageIdentifier === targetPackage
    ) {
      errorMsg.value =
        err instanceof Error ? err.message : t("overlay.previewFailed");
    }
  } finally {
    previewing.value = false;
  }
}

async function handleSave() {
  if (loadError.value) return;
  const targetFeed = props.feedSlug;
  const targetPackage = props.packageIdentifier;
  saving.value = true;
  errorMsg.value = null;
  try {
    const overlay = buildSpec();
    if (isSpecEmpty(overlay)) {
      errorMsg.value = t("overlay.emptyOverlayError");
      return;
    }
    const { data, error } = await apiClient.PUT(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/overlay",
      {
        params: {
          path: {
            feedSlug: targetFeed,
            packageIdentifier: targetPackage,
          },
        },
        body: { overlay },
      },
    );
    const sameTarget =
      props.feedSlug === targetFeed &&
      props.packageIdentifier === targetPackage;
    if (error || !data) {
      if (sameTarget) {
        errorMsg.value = formatApiError(error, t("overlay.saveFailed"));
      }
      return;
    }
    if (sameTarget) {
      hasStoredOverlay.value = Boolean(data.overlay);
      populateForm(data.overlay);
    }
    toast.add({
      title: t("overlay.savedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
  } catch (err) {
    if (
      props.feedSlug === targetFeed &&
      props.packageIdentifier === targetPackage
    ) {
      errorMsg.value =
        err instanceof Error ? err.message : t("overlay.saveFailed");
    }
  } finally {
    saving.value = false;
  }
}

async function handleReapply() {
  if (
    loadError.value ||
    !props.selectedVersion ||
    isDirty.value ||
    isImmutableLocked.value
  ) {
    return;
  }
  const targetFeed = props.feedSlug;
  const targetPackage = props.packageIdentifier;
  const targetVersion = props.selectedVersion;
  reapplying.value = true;
  errorMsg.value = null;
  try {
    const { error } = await apiClient.POST(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/overlay/reapply",
      {
        params: {
          path: {
            feedSlug: targetFeed,
            packageIdentifier: targetPackage,
          },
        },
        body: { version: targetVersion },
      },
    );
    const sameTarget =
      props.feedSlug === targetFeed &&
      props.packageIdentifier === targetPackage;
    if (error) {
      if (sameTarget) {
        errorMsg.value = formatApiError(error, t("overlay.reapplyFailed"));
      }
      return;
    }
    if (sameTarget) preview.value = null;
    toast.add({
      title: t("overlay.reappliedToast", { version: targetVersion }),
      icon: "i-lucide-layers",
      color: "success",
    });
    if (sameTarget) emit("reapplied");
  } catch (err) {
    if (
      props.feedSlug === targetFeed &&
      props.packageIdentifier === targetPackage
    ) {
      errorMsg.value =
        err instanceof Error ? err.message : t("overlay.reapplyFailed");
    }
  } finally {
    reapplying.value = false;
  }
}

async function confirmDelete() {
  if (loadError.value) return;
  const targetFeed = props.feedSlug;
  const targetPackage = props.packageIdentifier;
  deleting.value = true;
  errorMsg.value = null;
  try {
    const { error } = await apiClient.DELETE(
      "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/overlay",
      {
        params: {
          path: {
            feedSlug: targetFeed,
            packageIdentifier: targetPackage,
          },
        },
      },
    );
    const sameTarget =
      props.feedSlug === targetFeed &&
      props.packageIdentifier === targetPackage;
    if (error) {
      if (sameTarget) {
        errorMsg.value = formatApiError(error, t("overlay.deleteFailed"));
      }
      deleteOpen.value = false;
      return;
    }
    deleteOpen.value = false;
    if (sameTarget) {
      hasStoredOverlay.value = false;
      preview.value = null;
      populateForm(null);
    }
    toast.add({
      title: t("overlay.deletedToast"),
      icon: "i-lucide-check",
      color: "success",
    });
  } catch (err) {
    deleteOpen.value = false;
    if (
      props.feedSlug === targetFeed &&
      props.packageIdentifier === targetPackage
    ) {
      errorMsg.value =
        err instanceof Error ? err.message : t("overlay.deleteFailed");
    }
  } finally {
    deleting.value = false;
  }
}

function confirmLeaveIfDirty(): boolean {
  if (!isDirty.value) return true;
  return window.confirm(t("overlay.unsavedChangesConfirm"));
}

onBeforeRouteLeave(() => confirmLeaveIfDirty());
onBeforeRouteUpdate(() => confirmLeaveIfDirty());

onMounted(() => {
  void loadOverlay();
});

watch(
  () => [props.feedSlug, props.packageIdentifier],
  () => {
    void loadOverlay();
  },
);

watch(
  () => props.selectedVersion,
  () => {
    preview.value = null;
  },
);

watch(currentSnapshot, () => {
  if (preview.value) preview.value = null;
});
</script>

<template>
  <UCard>
    <template #header>
      <div class="flex flex-wrap items-start justify-between gap-2">
        <div>
          <h2 class="text-sm font-medium text-highlighted">
            {{ t("overlay.title") }}
          </h2>
          <p class="mt-0.5 text-xs text-muted">
            {{ t("overlay.subtitle") }}
          </p>
        </div>
        <StatusDot
          v-if="hasStoredOverlay"
          tone="success"
          :label="t('overlay.configured')"
        />
      </div>
    </template>

    <div v-if="loading" class="space-y-3" aria-busy="true">
      <USkeleton class="h-9 w-full" />
      <USkeleton class="h-9 w-full" />
      <USkeleton class="h-20 w-full" />
    </div>

    <div v-else class="space-y-5">
      <UAlert
        v-if="loadError"
        color="error"
        variant="subtle"
        icon="i-lucide-circle-alert"
        :description="loadError"
      />

      <UAlert
        v-if="errorMsg"
        color="error"
        variant="subtle"
        icon="i-lucide-circle-alert"
        :description="errorMsg"
      />

      <div class="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
        <UFormField :label="t('overlay.allowedArchitectures')">
          <UInput
            v-model="form.allowedArchitecturesText"
            placeholder="x64, arm64"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.excludedArchitectures')">
          <UInput
            v-model="form.excludedArchitecturesText"
            placeholder="x86"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.allowedLocales')">
          <UInput
            v-model="form.allowedLocalesText"
            placeholder="en-US, ru-RU"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.allowedInstallerTypes')">
          <UInput
            v-model="form.allowedInstallerTypesText"
            placeholder="msi, wix, msix"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.excludedInstallerTypes')">
          <UInput
            v-model="form.excludedInstallerTypesText"
            placeholder="exe, portable"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.scopeOverride')">
          <USelect
            v-model="form.scopeOverride"
            :items="scopeOptions"
            value-key="value"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.upgradeBehaviorOverride')">
          <USelect
            v-model="form.upgradeBehaviorOverride"
            :items="upgradeBehaviorOptions"
            value-key="value"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.elevationRequirementOverride')">
          <USelect
            v-model="form.elevationRequirementOverride"
            :items="elevationOptions"
            value-key="value"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.requireExplicitUpgradeOverride')">
          <USelect
            v-model="form.requireExplicitUpgradeOverride"
            :items="explicitUpgradeOptions"
            value-key="value"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.channelOverride')">
          <UInput
            v-model="form.channelOverride"
            placeholder="lts"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.monikerOverride')">
          <UInput
            v-model="form.monikerOverride"
            placeholder="corp-app"
            class="w-full font-mono"
          />
        </UFormField>
        <UFormField :label="t('overlay.additionalTags')">
          <UInput
            v-model="form.additionalTagsText"
            placeholder="corp, approved"
            class="w-full font-mono"
          />
        </UFormField>
      </div>

      <UFormField :label="t('overlay.additionalCommands')">
        <UInput
          v-model="form.additionalCommandsText"
          placeholder="mytool"
          class="w-full font-mono"
        />
      </UFormField>

      <UFormField :label="t('overlay.installationNotesOverride')">
        <UTextarea
          v-model="form.installationNotesOverride"
          :rows="2"
          class="w-full"
        />
      </UFormField>

      <div class="space-y-3 rounded-lg border border-default bg-muted/30 p-4">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <h3 class="text-xs font-medium text-highlighted">
            {{ t("overlay.switchesTitle") }}
          </h3>
          <USwitch
            v-model="form.appendCustomSwitch"
            size="sm"
            :label="t('overlay.appendCustomSwitch')"
          />
        </div>
        <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <UFormField :label="t('overlay.switchSilent')">
            <UInput v-model="form.silentSwitch" class="w-full font-mono" />
          </UFormField>
          <UFormField :label="t('overlay.switchSilentWithProgress')">
            <UInput
              v-model="form.silentWithProgressSwitch"
              class="w-full font-mono"
            />
          </UFormField>
          <UFormField :label="t('overlay.switchInteractive')">
            <UInput v-model="form.interactiveSwitch" class="w-full font-mono" />
          </UFormField>
          <UFormField :label="t('overlay.switchInstallLocation')">
            <UInput
              v-model="form.installLocationSwitch"
              class="w-full font-mono"
            />
          </UFormField>
          <UFormField :label="t('overlay.switchLog')">
            <UInput v-model="form.logSwitch" class="w-full font-mono" />
          </UFormField>
          <UFormField :label="t('overlay.switchUpgrade')">
            <UInput v-model="form.upgradeSwitch" class="w-full font-mono" />
          </UFormField>
          <UFormField :label="t('overlay.switchCustom')">
            <UInput v-model="form.customSwitch" class="w-full font-mono" />
          </UFormField>
          <UFormField :label="t('overlay.switchRepair')">
            <UInput v-model="form.repairSwitch" class="w-full font-mono" />
          </UFormField>
        </div>
      </div>

      <div class="space-y-3 rounded-lg border border-default bg-muted/30 p-4">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <h3 class="text-xs font-medium text-highlighted">
            {{ t("overlay.returnCodesTitle") }}
          </h3>
          <div class="flex flex-wrap items-center gap-3">
            <USwitch
              v-model="form.replaceExpectedReturnCodes"
              size="sm"
              :label="t('overlay.replaceReturnCodes')"
            />
            <UButton
              size="xs"
              variant="soft"
              color="neutral"
              icon="i-lucide-plus"
              :disabled="isBusy"
              @click="addReturnCodeRow"
            >
              {{ t("overlay.addReturnCode") }}
            </UButton>
          </div>
        </div>

        <div
          v-for="row in returnCodes"
          :key="row.uid"
          class="flex flex-wrap items-center gap-2"
        >
          <UInput
            v-model="row.code"
            placeholder="3010"
            :aria-label="t('overlay.returnCodeLabel')"
            class="w-28 font-mono tabular-nums"
          />
          <USelect
            v-model="row.response"
            :items="returnResponseOptions"
            :aria-label="t('overlay.returnResponseLabel')"
            class="w-full font-mono sm:w-64"
          />
          <UInput
            v-model="row.url"
            type="url"
            :placeholder="t('overlay.returnCodeUrl')"
            :aria-label="t('overlay.returnCodeUrlLabel')"
            class="min-w-48 flex-1 font-mono"
          />
          <UButton
            size="xs"
            color="error"
            variant="ghost"
            icon="i-lucide-x"
            :aria-label="t('common.delete')"
            :disabled="isBusy"
            @click="removeReturnCodeRow(row.uid)"
          />
        </div>
      </div>

      <div class="flex flex-wrap items-center justify-between gap-2 pt-1">
        <UButton
          v-if="hasStoredOverlay && !loadError"
          size="sm"
          color="error"
          variant="ghost"
          icon="i-lucide-trash-2"
          :disabled="isBusy"
          @click="deleteOpen = true"
        >
          {{ t("common.delete") }}
        </UButton>
        <div v-else />

        <div class="flex flex-wrap items-center gap-2">
          <UButton
            size="sm"
            variant="soft"
            color="neutral"
            icon="i-lucide-git-compare"
            :loading="previewing"
            :disabled="isBusy || Boolean(loadError)"
            @click="handlePreview"
          >
            {{ t("overlay.previewButton") }}
          </UButton>
          <UTooltip
            v-if="
              hasStoredOverlay &&
              !loadError &&
              props.selectedVersion &&
              props.canReapply
            "
            :text="reapplyDisabledReason"
            :disabled="!reapplyDisabledReason"
          >
            <span
              class="inline-flex"
              :tabindex="reapplyDisabledReason ? 0 : undefined"
            >
              <UButton
                size="sm"
                variant="soft"
                color="warning"
                icon="i-lucide-layers"
                :loading="reapplying"
                :disabled="isBusy || Boolean(reapplyDisabledReason)"
                @click="handleReapply"
              >
                {{
                  t("overlay.reapplyButton", {
                    version: props.selectedVersion,
                  })
                }}
              </UButton>
            </span>
          </UTooltip>
          <UButton
            v-if="!loadError"
            size="sm"
            icon="i-lucide-save"
            :loading="saving"
            :disabled="isBusy"
            @click="handleSave"
          >
            {{ t("common.save") }}
          </UButton>
        </div>
      </div>

      <div v-if="preview" class="space-y-3 pt-2">
        <div
          class="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-default bg-muted/40 px-3 py-2 text-xs"
        >
          <div class="flex flex-wrap items-center gap-2">
            <span class="font-mono font-medium text-highlighted">
              v{{ preview.version }}
            </span>
            <span class="text-dimmed">·</span>
            <span class="text-muted">
              {{
                t("overlay.removedInstallers", {
                  removed: preview.removedInstallerCount,
                  total: preview.originalInstallerCount,
                })
              }}
            </span>
          </div>
          <div class="flex flex-wrap gap-1">
            <UBadge
              v-for="(rule, idx) in preview.appliedRules"
              :key="`${rule}-${idx}`"
              size="xs"
              color="neutral"
              variant="subtle"
              class="font-mono"
            >
              {{ rule }}
            </UBadge>
          </div>
        </div>

        <ManifestDiffViewer
          :left-title="t('overlay.diffOriginal')"
          :right-title="t('overlay.diffPatched')"
          :left-text="JSON.stringify(preview.originalManifest, null, 2)"
          :right-text="JSON.stringify(preview.patchedManifest, null, 2)"
        />
      </div>
    </div>

    <ConfirmModal
      v-model:open="deleteOpen"
      :title="t('overlay.deleteTitle')"
      :description="t('overlay.deleteDesc', { id: props.packageIdentifier })"
      :confirm-label="t('common.delete')"
      :loading="deleting"
      @confirm="confirmDelete"
    />
  </UCard>
</template>
