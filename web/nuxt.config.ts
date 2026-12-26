// https://nuxt.com/docs/api/configuration/nuxt-config
export default defineNuxtConfig({
  modules: ["@nuxt/eslint", "@nuxt/ui", "@pinia/nuxt", "@nuxtjs/i18n"],

  // Single-container static SPA embedded into WingKitty.Api/wwwroot (zero Node.js in production)
  ssr: false,

  devtools: {
    enabled: true,
  },

  app: {
    head: {
      title: "WingKitty — Enterprise WinGet Server",
    },
  },

  css: ["~/assets/css/main.css"],

  ui: {
    fonts: false,
    eslint: {
      rules: {
        "no-unknown-classes": "error",
        "no-conflicting-classes": "error",
        "no-palette-colors": "error",
      },
    },
  },

  compatibilityDate: "2026-06-30",

  nitro: {
    devProxy: {
      "/api": {
        target: "http://localhost:5080/api",
        changeOrigin: true,
      },
    },
  },

  eslint: {
    config: {
      // Formatting is owned by Prettier (eslint-config-prettier disables conflicting ESLint rules)
      stylistic: false,
    },
  },

  i18n: {
    defaultLocale: "en",
    strategy: "no_prefix",
    langDir: "locales",
    locales: [
      {code: "en", name: "English", file: "en.json"},
      {code: "ru", name: "Русский", file: "ru.json"},
    ],
  },
});
