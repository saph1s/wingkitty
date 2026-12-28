<script setup lang="ts">
interface DiffLine {
  kind: "same" | "added" | "removed";
  leftNum: number | null;
  rightNum: number | null;
  text: string;
}

const props = defineProps<{
  leftTitle?: string;
  rightTitle?: string;
  leftText: string;
  rightText: string;
}>();

const { t } = useI18n();

const diffLines = computed<DiffLine[]>(() => {
  const a = props.leftText ? props.leftText.split("\n") : [];
  const b = props.rightText ? props.rightText.split("\n") : [];

  // Guard LCS DP matrix memory for very large manifests (>600 lines fallback to simple compare).
  if (a.length * b.length > 360_000) {
    const fallback: DiffLine[] = [];
    const max = Math.max(a.length, b.length);
    for (let i = 0; i < max; i++) {
      const al = a[i];
      const bl = b[i];
      if (al === bl && al !== undefined) {
        fallback.push({
          kind: "same",
          leftNum: i + 1,
          rightNum: i + 1,
          text: al,
        });
      } else {
        if (al !== undefined) {
          fallback.push({
            kind: "removed",
            leftNum: i + 1,
            rightNum: null,
            text: al,
          });
        }
        if (bl !== undefined) {
          fallback.push({
            kind: "added",
            leftNum: null,
            rightNum: i + 1,
            text: bl,
          });
        }
      }
    }
    return fallback;
  }

  const m = a.length;
  const n = b.length;
  const dp: number[][] = Array.from({ length: m + 1 }, () =>
    new Array<number>(n + 1).fill(0),
  );

  for (let i = m - 1; i >= 0; i--) {
    for (let j = n - 1; j >= 0; j--) {
      if (a[i] === b[j]) {
        dp[i]![j] = dp[i + 1]![j + 1]! + 1;
      } else {
        dp[i]![j] = Math.max(dp[i + 1]![j]!, dp[i]![j + 1]!);
      }
    }
  }

  const lines: DiffLine[] = [];
  let i = 0;
  let j = 0;
  while (i < m && j < n) {
    if (a[i] === b[j]) {
      lines.push({
        kind: "same",
        leftNum: i + 1,
        rightNum: j + 1,
        text: a[i]!,
      });
      i++;
      j++;
    } else if (dp[i + 1]![j]! >= dp[i]![j + 1]!) {
      lines.push({
        kind: "removed",
        leftNum: i + 1,
        rightNum: null,
        text: a[i]!,
      });
      i++;
    } else {
      lines.push({
        kind: "added",
        leftNum: null,
        rightNum: j + 1,
        text: b[j]!,
      });
      j++;
    }
  }
  while (i < m) {
    lines.push({
      kind: "removed",
      leftNum: i + 1,
      rightNum: null,
      text: a[i]!,
    });
    i++;
  }
  while (j < n) {
    lines.push({ kind: "added", leftNum: null, rightNum: j + 1, text: b[j]! });
    j++;
  }
  return lines;
});

const addedCount = computed(
  () => diffLines.value.filter((l) => l.kind === "added").length,
);
const removedCount = computed(
  () => diffLines.value.filter((l) => l.kind === "removed").length,
);
</script>

<template>
  <div class="overflow-hidden rounded-lg border border-default">
    <div
      class="flex flex-wrap items-center justify-between gap-2 border-b border-default bg-muted px-3 py-2 font-mono text-xs"
    >
      <div class="flex items-center gap-2 text-muted">
        <span>{{ leftTitle || t("diff.previous") }}</span>
        <UIcon name="i-lucide-arrow-right" class="size-3.5 text-dimmed" />
        <span class="text-highlighted">
          {{ rightTitle || t("diff.current") }}
        </span>
      </div>
      <div class="flex items-center gap-3 tabular-nums">
        <span class="text-success">+{{ addedCount }}</span>
        <span class="text-error">-{{ removedCount }}</span>
      </div>
    </div>

    <div class="max-h-96 overflow-auto bg-default font-mono text-xs leading-5">
      <div
        v-for="(line, idx) in diffLines"
        :key="idx"
        class="flex px-2"
        :class="
          line.kind === 'added'
            ? 'bg-success/10 text-highlighted'
            : line.kind === 'removed'
              ? 'bg-error/10 text-toned'
              : 'text-default'
        "
      >
        <span
          class="w-9 shrink-0 select-none pr-2 text-right text-dimmed tabular-nums"
        >
          {{ line.leftNum ?? "" }}
        </span>
        <span
          class="w-9 shrink-0 select-none pr-2 text-right text-dimmed tabular-nums"
        >
          {{ line.rightNum ?? "" }}
        </span>
        <span
          class="w-4 shrink-0 select-none font-semibold"
          :class="
            line.kind === 'added'
              ? 'text-success'
              : line.kind === 'removed'
                ? 'text-error'
                : 'text-dimmed'
          "
        >
          {{
            line.kind === "added" ? "+" : line.kind === "removed" ? "-" : " "
          }}
        </span>
        <span class="whitespace-pre">{{ line.text }}</span>
      </div>
    </div>
  </div>
</template>
