<script setup lang="ts">
import { Graph, GraphLayoutType } from "@unovis/ts";
import { VisGraph, VisSingleContainer } from "@unovis/vue";
import { formatNumber } from "~/api/client";
import type { components } from "~/api/schema";

type TopologyDto = components["schemas"]["FeedTopologyDto"];
type TopologyNode = components["schemas"]["FeedTopologyNodeDto"];

interface GraphNodeDatum {
  id: string;
  label: string;
  subLabel: string;
  group: string;
  feedType: TopologyNode["feedType"];
}

interface GraphLinkDatum {
  source: string;
  target: string;
  priority: number;
}

const props = defineProps<{
  topology: TopologyDto;
}>();

const router = useRouter();
const { t, locale } = useI18n();

function feedTypeLabel(type: TopologyNode["feedType"]) {
  if (type === "Virtual") return t("feeds.typeVirtual");
  if (type === "Mirror") return t("feeds.typeMirror");
  return t("feeds.typeHosted");
}

const graphData = computed(() => {
  const nodes: GraphNodeDatum[] = props.topology.nodes.map((n) => ({
    id: n.slug,
    label: n.displayName,
    subLabel: `${feedTypeLabel(n.feedType)} · ${formatNumber(n.packageCount, locale.value)}`,
    group: n.feedType === "Virtual" ? "virtual" : "member",
    feedType: n.feedType,
  }));

  const links: GraphLinkDatum[] = props.topology.edges.map((e) => ({
    source: e.sourceSlug,
    target: e.targetSlug,
    priority: Number(e.priority),
  }));

  return { nodes, links };
});

const nodeLabel = (n: GraphNodeDatum) => n.label;
const nodeSubLabel = (n: GraphNodeDatum) => n.subLabel;
const nodeGroup = (n: GraphNodeDatum) => n.group;
const nodeStroke = (n: GraphNodeDatum) =>
  n.feedType === "Virtual"
    ? "var(--ui-primary)"
    : "var(--vis-graph-node-stroke-color)";
const nodeFill = (n: GraphNodeDatum) =>
  n.feedType === "Virtual" ? "var(--ui-bg-elevated)" : "var(--ui-bg-accented)";
// IMPORTANT: Avoid leading '#' in Unovis link labels — Unovis treats '#id' as an SVG <use href> symbol!
const linkLabel = (l: GraphLinkDatum) => ({ text: `P${l.priority}` });

const events = {
  [Graph.selectors.node]: {
    click: (n: GraphNodeDatum) => {
      if (n?.id) void router.push(`/feeds/${encodeURIComponent(n.id)}`);
    },
  },
};
</script>

<template>
  <div
    data-wk-chart
    data-wk-topology-graph
    class="h-64 w-full overflow-hidden rounded-lg border border-default bg-muted/30"
  >
    <VisSingleContainer :data="graphData" :height="256">
      <VisGraph
        :layout-type="GraphLayoutType.Parallel"
        :layout-node-group="nodeGroup"
        :layout-group-order="['virtual', 'member']"
        :node-label="nodeLabel"
        :node-sub-label="nodeSubLabel"
        :node-label-trim="false"
        :node-sub-label-trim="false"
        :node-stroke="nodeStroke"
        :node-fill="nodeFill"
        :node-stroke-width="2"
        :link-arrow="'single'"
        :link-label="linkLabel"
        :disable-zoom="true"
        :disable-drag="true"
        :events="events"
      />
    </VisSingleContainer>
  </div>
</template>
