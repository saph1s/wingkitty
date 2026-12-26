<script setup lang="ts">
import {VisArea, VisAxis, VisLine, VisXYContainer} from "@unovis/vue";

export interface DownloadPoint {
  dayIndex: number;
  label: string;
  downloads: number;
}

const props = defineProps<{
  data: DownloadPoint[];
}>();

const x = (d: DownloadPoint) => d.dayIndex;
const y = (d: DownloadPoint) => d.downloads;
const tickFormat = (value: number) =>
  props.data[Math.round(value)]?.label ?? "";
</script>

<template>
  <div class="h-64 w-full">
    <VisXYContainer :data="data" :height="256">
      <VisArea :x="x" :y="y" :opacity="0.18"/>
      <VisLine :x="x" :y="y" :line-width="2"/>
      <VisAxis type="x" :tick-format="tickFormat"/>
      <VisAxis type="y"/>
    </VisXYContainer>
  </div>
</template>
