<script setup lang="ts">
import { useAuthStore } from "~/stores/auth";

definePageMeta({
  layout: "auth",
});

const { t } = useI18n();
const auth = useAuthStore();
const router = useRouter();

useHead(() => ({
  title: auth.setupRequired ? t("auth.setupTitle") : t("auth.loginTitle"),
}));

const username = ref("");
const password = ref("");
const email = ref("");
const displayName = ref("");
const submitting = ref(false);
const initializing = ref(!auth.loaded);
const errorMsg = ref<string | null>(null);

onMounted(async () => {
  try {
    await auth.fetchSession();
    if (auth.isAuthenticated) {
      await router.push("/");
    }
  } finally {
    initializing.value = false;
  }
});

async function handleSubmit() {
  submitting.value = true;
  errorMsg.value = null;
  try {
    const res = auth.setupRequired
      ? await auth.setupInitialAdmin(
          {
            username: username.value.trim(),
            password: password.value,
            email: email.value.trim() || null,
            displayName: displayName.value.trim() || null,
          },
          t("auth.setupFailed"),
        )
      : await auth.loginLocal(
          username.value.trim(),
          password.value,
          t("auth.invalidCredentials"),
        );

    if (!res.ok) {
      errorMsg.value = res.error ?? t("auth.authFailed");
      return;
    }

    await router.push("/");
  } finally {
    submitting.value = false;
  }
}

function startOidc() {
  window.location.href = "/api/v1/auth/oidc/login?returnUrl=/";
}
</script>

<template>
  <div class="w-full max-w-sm space-y-6">
    <template v-if="initializing">
      <div class="space-y-2">
        <USkeleton class="h-7 w-40" />
        <USkeleton class="h-4 w-64" />
      </div>

      <UCard>
        <div class="space-y-4">
          <div class="space-y-2">
            <USkeleton class="h-3.5 w-20" />
            <USkeleton class="h-9 w-full" />
          </div>
          <div class="space-y-2">
            <USkeleton class="h-3.5 w-20" />
            <USkeleton class="h-9 w-full" />
          </div>
          <USkeleton class="h-9 w-full" />
        </div>
      </UCard>
    </template>

    <template v-else>
      <div class="space-y-1.5">
        <h1 class="text-2xl font-medium text-highlighted">
          {{ auth.setupRequired ? t("auth.setupTitle") : t("auth.loginTitle") }}
        </h1>
        <p class="text-sm text-muted">
          {{
            auth.setupRequired
              ? t("auth.setupSubtitle")
              : t("auth.loginSubtitle")
          }}
        </p>
      </div>

      <UCard>
        <div class="space-y-4">
          <UAlert
            v-if="errorMsg"
            color="error"
            variant="subtle"
            icon="i-lucide-circle-alert"
            :description="errorMsg"
          />

          <template v-if="!auth.setupRequired && auth.oidcEnabled">
            <UButton
              block
              size="md"
              icon="i-lucide-key-round"
              @click="startOidc"
            >
              {{ t("auth.signInOidc") }}
            </UButton>
            <USeparator :label="t('auth.orDivider')" />
          </template>

          <form class="space-y-4" @submit.prevent="handleSubmit">
            <UFormField :label="t('auth.username')" required>
              <UInput
                v-model="username"
                autocomplete="username"
                autofocus
                required
                class="w-full"
              />
            </UFormField>

            <UFormField :label="t('auth.password')" required>
              <UInput
                v-model="password"
                type="password"
                :autocomplete="
                  auth.setupRequired ? 'new-password' : 'current-password'
                "
                required
                class="w-full"
              />
            </UFormField>

            <template v-if="auth.setupRequired">
              <UFormField :label="t('auth.displayName')">
                <UInput v-model="displayName" class="w-full" />
              </UFormField>

              <UFormField :label="t('auth.email')">
                <UInput v-model="email" type="email" class="w-full" />
              </UFormField>
            </template>

            <UButton
              type="submit"
              block
              size="md"
              :loading="submitting"
              :color="
                !auth.setupRequired && auth.oidcEnabled ? 'neutral' : 'primary'
              "
              :variant="
                !auth.setupRequired && auth.oidcEnabled ? 'outline' : 'solid'
              "
            >
              {{
                auth.setupRequired
                  ? t("auth.createAdmin")
                  : t("auth.signInLocal")
              }}
            </UButton>
          </form>
        </div>
      </UCard>

      <div v-if="!auth.setupRequired" class="text-center">
        <UButton to="/feeds" variant="link" size="sm" color="neutral">
          {{ t("auth.browsePublic") }}
        </UButton>
      </div>
    </template>
  </div>
</template>
