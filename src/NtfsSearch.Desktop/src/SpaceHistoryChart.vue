<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { SpaceHistoryResult } from './desktop'
import { formatBytes, formatCount, formatDateTime, t } from './localization'

const props = defineProps<{ result: SpaceHistoryResult }>()
const cursor = ref<number>()
const current = computed(() => props.result.samples[cursor.value ?? props.result.samples.length - 1])
watch(() => props.result, () => { cursor.value = undefined })

function x(timeMs: number) {
  const { fromMs, toMs } = props.result
  return 1000 * (timeMs - fromMs) / (toMs - fromMs)
}

// 采样和覆盖区间都按时间排序。每个区间单独画一段线，避免把停机期间的两端连起来。
const chart = computed(() => {
  const { samples, coverage } = props.result
  let low = Infinity, high = -Infinity
  for (const sample of samples) {
    low = Math.min(low, sample.freeBytes)
    high = Math.max(high, sample.freeBytes)
  }
  const y = (bytes: number) => high === low ? 50 : 96 - 92 * (bytes - low) / (high - low)
  let index = 0
  const segments = coverage.map(({ startMs, endMs }) => {
    const first = index
    const points: string[] = []
    while (index < samples.length && samples[index].timeMs <= endMs) {
      const sample = samples[index++]
      points.push(x(sample.timeMs).toFixed(3) + ',' + y(sample.freeBytes).toFixed(2))
    }
    return { left: x(startMs), right: x(endMs), first, end: index, points: points.join(' ') }
  })
  return { low, high, segments, y }
})

function inspect(event: PointerEvent) {
  const bounds = (event.currentTarget as HTMLElement).getBoundingClientRect()
  const position = (event.clientX - bounds.left) * 1000 / bounds.width
  const segment = chart.value.segments.find(range => range.left <= position && position <= range.right)
  if (!segment || segment.first === segment.end) {
    cursor.value = undefined
    return
  }
  // 长时间范围可能有数万次采样，移动鼠标时只在当前段内二分查找。
  const samples = props.result.samples
  let left = segment.first, right = segment.end - 1
  while (left < right) {
    const middle = Math.floor((left + right) / 2)
    if (x(samples[middle].timeMs) < position) left = middle + 1
    else right = middle
  }
  cursor.value = left > segment.first && position - x(samples[left - 1].timeMs) < x(samples[left].timeMs) - position
    ? left - 1 : left
}

function navigate(event: KeyboardEvent) {
  const last = props.result.samples.length - 1
  const index = cursor.value ?? last
  switch (event.key) {
    case 'ArrowLeft': case 'ArrowDown': cursor.value = Math.max(0, index - 1); break
    case 'ArrowRight': case 'ArrowUp': cursor.value = Math.min(last, index + 1); break
    case 'Home': cursor.value = 0; break
    case 'End': cursor.value = last; break
    default: return
  }
  event.preventDefault()
}
</script>

<template>
  <figure class="history-chart">
    <figcaption>
      <strong>{{ t('history.freeSpace') }}</strong>
      <span v-if="current">{{ formatDateTime(current.timeMs) }} · <b :title="formatCount(current.freeBytes) + ' B'">{{ formatBytes(current.freeBytes) }}</b></span>
    </figcaption>
    <div v-if="current" class="history-plot">
      <div class="history-axis">
        <span :title="formatCount(chart.high) + ' B'">{{ formatBytes(chart.high) }}</span>
        <span v-if="chart.low !== chart.high" :title="formatCount(chart.low) + ' B'">{{ formatBytes(chart.low) }}</span>
      </div>
      <div class="history-series" tabindex="0" role="slider" :aria-label="t('history.freeSpace')"
        :aria-valuemin="0" :aria-valuemax="result.samples.length - 1" :aria-valuenow="cursor ?? result.samples.length - 1"
        :aria-valuetext="formatDateTime(current.timeMs) + ' · ' + formatBytes(current.freeBytes)"
        @pointermove="inspect" @pointerleave="cursor = undefined" @keydown="navigate">
        <svg viewBox="0 0 1000 100" preserveAspectRatio="none" aria-hidden="true">
          <rect v-for="segment in chart.segments" :key="segment.left" :x="segment.left" :width="segment.right - segment.left"
            height="100" fill="var(--surface)" />
          <path d="M0 4H1000 M0 50H1000 M0 96H1000" stroke="var(--border)" stroke-dasharray="4 3" vector-effect="non-scaling-stroke" />
          <template v-for="segment in chart.segments" :key="segment.left">
            <polyline v-if="segment.end - segment.first > 1" :points="segment.points" fill="none"
              stroke="var(--accent)" stroke-width="2" vector-effect="non-scaling-stroke" />
            <line v-else-if="segment.end > segment.first" :x1="x(result.samples[segment.first].timeMs)"
              :x2="x(result.samples[segment.first].timeMs)" :y1="chart.y(result.samples[segment.first].freeBytes)"
              :y2="chart.y(result.samples[segment.first].freeBytes)" stroke="var(--accent)" stroke-linecap="round"
              stroke-width="5" vector-effect="non-scaling-stroke" />
          </template>
        </svg>
        <i :style="{ left: x(current.timeMs) / 10 + '%', top: chart.y(current.freeBytes) + '%' }"></i>
      </div>
      <div class="history-time"><span>{{ formatDateTime(result.fromMs) }}</span><span>{{ formatDateTime(result.toMs) }}</span></div>
    </div>
    <p v-else>{{ t('history.noSamples') }}</p>
  </figure>
</template>

<style scoped>
.history-chart { margin: 0; font-variant-numeric: tabular-nums; color: var(--muted); }
.history-chart strong { color: #192538; }
.history-chart b { color: var(--accent); }
.history-chart figcaption, .history-time, .history-axis { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.history-plot { display: grid; grid-template-columns: auto 1fr; gap: 5px 12px; margin-top: 6px; font-size: 12px; }
.history-axis { flex-direction: column; align-items: flex-end; justify-content: space-between; }
.history-axis:has(:only-child) { justify-content: center; }
.history-time { grid-column: 2; }
.history-series {
  position: relative;
  height: clamp(82px, 17vh, 180px);
  cursor: crosshair;
  background: repeating-linear-gradient(135deg, #f5f7fc 0 4px, #e6ebf4 4px 6px);
}
.history-series svg { display: block; width: 100%; height: 100%; }
.history-series i {
  position: absolute;
  width: 9px;
  height: 9px;
  transform: translate(-50%, -50%);
  border: 2px solid var(--surface);
  border-radius: 50%;
  background: var(--accent);
  pointer-events: none;
}
</style>
