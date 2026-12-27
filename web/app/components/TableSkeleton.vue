<script setup lang="ts">
const props = withDefaults(
  defineProps<{
    rows?: number;
    columns?: number;
    showHeader?: boolean;
    twoLineFirst?: boolean;
  }>(),
  {
    rows: 5,
    columns: 4,
    showHeader: true,
    twoLineFirst: true,
  },
);

const firstColWidths = ["w-40", "w-48", "w-36", "w-44", "w-32", "w-44"];
const subColWidths = ["w-28", "w-36", "w-24", "w-32", "w-28", "w-24"];
const midColWidths = ["w-16", "w-20", "w-14", "w-20", "w-16"];
const lastColWidths = ["w-14", "w-16", "w-12", "w-14", "w-16", "w-12"];

const middleCount = computed(() => Math.max(0, props.columns - 2));

function pick(list: string[], idx: number): string {
  return list[idx % list.length] ?? list[0]!;
}
</script>

<template>
  <div class="w-full overflow-hidden" aria-busy="true">
    <div
      v-if="showHeader"
      class="flex items-center gap-4 border-b border-default px-4 py-3"
    >
      <div class="min-w-0 flex-1 overflow-hidden">
        <USkeleton class="h-3 w-24 max-w-full" />
      </div>
      <div
        v-for="col in middleCount"
        :key="`h-${col}`"
        class="hidden w-24 shrink-0 overflow-hidden sm:block"
      >
        <USkeleton class="h-3 w-14 max-w-full" />
      </div>
      <div
        v-if="columns > 1"
        class="flex w-20 shrink-0 justify-end overflow-hidden"
      >
        <USkeleton class="h-3 w-12 max-w-full" />
      </div>
    </div>

    <div class="divide-y divide-default">
      <div
        v-for="row in rows"
        :key="row"
        class="flex items-center gap-4 px-4 py-3.5"
      >
        <div class="min-w-0 flex-1 space-y-1.5 overflow-hidden">
          <USkeleton
            class="h-3.5 max-w-full"
            :class="pick(firstColWidths, row - 1)"
          />
          <USkeleton
            v-if="twoLineFirst"
            class="h-3 max-w-full"
            :class="pick(subColWidths, row - 1)"
          />
        </div>

        <div
          v-for="col in middleCount"
          :key="`c-${row}-${col}`"
          class="hidden w-24 shrink-0 overflow-hidden sm:block"
        >
          <USkeleton
            class="h-3.5 max-w-full"
            :class="pick(midColWidths, row + col)"
          />
        </div>

        <div
          v-if="columns > 1"
          class="flex w-20 shrink-0 justify-end overflow-hidden"
        >
          <USkeleton
            class="h-3.5 max-w-full"
            :class="pick(lastColWidths, row - 1)"
          />
        </div>
      </div>
    </div>
  </div>
</template>
