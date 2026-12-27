// https://nuxt.com/docs/api/configuration/nuxt-config
export default defineNuxtConfig({
  modules: ["@nuxt/eslint", "@nuxt/ui", "@pinia/nuxt", "@nuxtjs/i18n"],

  // Single-container static SPA embedded into WingKitty.Api/wwwroot (zero Node.js in production)
  ssr: false,

  devtools: {
    enabled: true,
  },

  app: {
    pageTransition: {
      name: "wk-page",
      mode: "out-in",
    },
    head: {
      title: "WingKitty",
      titleTemplate: "%s · WingKitty",
      meta: [
        { name: "viewport", content: "width=device-width, initial-scale=1" },
      ],
    },
  },

  css: [
    "@fontsource/ibm-plex-sans/latin-400.css",
    "@fontsource/ibm-plex-sans/latin-500.css",
    "@fontsource/ibm-plex-sans/latin-600.css",
    "@fontsource/ibm-plex-sans/cyrillic-400.css",
    "@fontsource/ibm-plex-sans/cyrillic-500.css",
    "@fontsource/ibm-plex-sans/cyrillic-600.css",
    "@fontsource/ibm-plex-mono/latin-400.css",
    "@fontsource/ibm-plex-mono/latin-500.css",
    "@fontsource/ibm-plex-mono/cyrillic-400.css",
    "@fontsource/ibm-plex-mono/cyrillic-500.css",
    "~/assets/css/main.css",
  ],

  colorMode: {
    preference: "system",
    fallback: "dark",
  },

  ui: {
    // Fonts are bundled locally via @fontsource for 100% air-gap / offline operation
    fonts: false,
    eslint: {
      rules: {
        "no-unknown-classes": "error",
        "no-conflicting-classes": "error",
        "no-palette-colors": "error",
      },
    },
  },

  icon: {
    // Fully offline / air-gap safe: inline all used icons into the static client bundle,
    // disable runtime server fetching and forbid external Iconify API requests.
    provider: "none",
    serverBundle: false,
    fallbackToApi: false,
    iconifyApiEndpoint: "",
    localApiEndpoint: "/_nuxt_icon",
    collections: ["lucide", "simple-icons"],
    clientBundle: {
      scan: true,
      includeCustomCollections: true,
    },
  },

  compatibilityDate: "2026-06-30",

  nitro: {
    devProxy: {
      "/api/v1": {
        target: "http://localhost:5080/api/v1",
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
      { code: "en", language: "en-US", name: "English", file: "en.json" },
      { code: "ru", language: "ru-RU", name: "Русский", file: "ru.json" },
    ],
  },
});
