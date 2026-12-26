export default defineAppConfig({
  ui: {
    colors: {
      primary: "cobalt",
      neutral: "slate",
    },
    skeleton: {
      base: "animate-pulse rounded-md bg-inverted/10",
    },
    card: {
      slots: {
        root: "rounded-xl",
        header: "px-5 py-4",
        title: "text-sm font-medium text-highlighted",
        description: "mt-0.5 text-xs text-muted",
        body: "p-5",
        footer: "px-5 py-4",
      },
      variants: {
        variant: {
          outline: {
            root: "bg-elevated ring ring-default divide-y divide-default",
          },
        },
      },
    },
    modal: {
      slots: {
        content: "rounded-xl",
        header: "px-6 py-4",
        body: "p-6",
        footer: "flex items-center justify-end gap-2 px-6 py-4",
        title: "text-base font-medium text-highlighted",
        description: "mt-0.5 text-xs text-muted",
      },
    },
    button: {
      slots: {
        base: "rounded-lg font-medium transition-colors duration-150 ease-out active:scale-[0.98]",
      },
    },
    table: {
      slots: {
        th: "px-4 py-3 text-xs font-medium text-muted",
        td: "px-4 py-3 text-sm text-default",
      },
    },
    tabs: {
      variants: {
        variant: {
          link: {
            list: "border-default gap-1 p-0",
            indicator: "h-0.5 rounded-none",
            trigger: "rounded-none px-3 py-2.5",
          },
        },
      },
    },
    dashboardToolbar: {
      slots: {
        root: "shrink-0 flex items-stretch justify-between border-b border-default px-4 sm:px-6 gap-2 overflow-x-auto min-h-0 h-12",
        left: "flex items-stretch gap-1.5",
        right: "flex items-center gap-2",
      },
    },
    navigationMenu: {
      slots: {
        label: "px-2.5 pt-4 pb-1.5 text-xs font-normal text-dimmed",
        link: "rounded-lg py-2 text-sm font-normal",
      },
    },
  },
});
