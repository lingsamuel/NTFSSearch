<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import SpaceHistoryChart from './SpaceHistoryChart.vue'
import type { SettingsStatus, SpaceHistoryResult } from './desktop'
import { formatBytes, formatCount, formatDateTime, t } from './localization'

const props = defineProps<{
  root: string
  visible: boolean
  result?: SpaceHistoryResult
  growth?: SettingsStatus['growth']
  error: string
}>()
const emit = defineEmits<{ query: [path: string, fromMs: number, toMs: number] }>()
const range = ref<number | 'custom'>(24)
const start = ref('')
const end = ref('')
const rangeError = ref(false)
const error = computed(() => props.error || props.result?.error)
const rowLimit = ref(200)
const path = ref('')
const columns = ['added', 'released', 'movedIn', 'movedOut'] as const
const breadcrumbs = computed(() => {
  const crumbs = [{ path: '', name: props.root }]
  const current = props.result?.path || path.value
  let prefix = props.root
  for (const name of current.slice(props.root.length).split('\\').filter(Boolean)) {
    prefix += name + '\\'
    crumbs.push({ name, path: prefix })
  }
  return crumbs
})
let fromMs: number, toMs: number

// 同一轮下钻、返回和切卷共用查询的起止时刻，以免父子目录的统计窗口不同。
function navigate(directory: string) {
  path.value = directory
  rowLimit.value = 200
  emit('query', directory, fromMs, toMs)
}

function apply() {
  rangeError.value = false
  if (range.value === 'custom') {
    const from = new Date(start.value).getTime(), to = new Date(end.value).getTime()
    if (!(from < to)) {
      rangeError.value = true
      return
    }
    fromMs = from
    toMs = to
  } else {
    toMs = Date.now()
    fromMs = toMs - range.value * 3600000
  }
  navigate(path.value)
}

function localTime(ms: number) {
  return new Date(ms - new Date(ms).getTimezoneOffset() * 60000).toISOString().slice(0, 16)
}

function selectRange() {
  if (range.value !== 'custom') return apply()
  start.value = localTime(fromMs)
  end.value = localTime(toMs)
}

onMounted(apply)
watch(() => props.root, () => navigate(''))
watch(() => props.visible, visible => {
  if (!visible) return
  if (range.value === 'custom') navigate(path.value)
  else apply()
})
</script>

<template>
  <section class="space-history" :aria-label="t('space.history')">
    <form class="history-controls" @submit.prevent="apply">
      <label>
        {{ t('history.range') }}
        <select v-model="range" name="history-range" class="scope-select" @change="selectRange">
          <option :value="1">{{ t('history.hour') }}</option>
          <option :value="24">{{ t('history.hours') }}</option>
          <option v-for="days in [7, 30]" :key="days" :value="days * 24">{{ t('history.days', { days }) }}</option>
          <option value="custom">{{ t('history.custom') }}</option>
        </select>
      </label>
      <template v-if="range === 'custom'">
        <label>{{ t('history.start') }} <input v-model="start" type="datetime-local" name="history-start" required max="9999-12-31T23:59"></label>
        <label>{{ t('history.end') }} <input v-model="end" type="datetime-local" name="history-end" required max="9999-12-31T23:59"></label>
      </template>
      <button type="submit" class="outlined-button">{{ t(range === 'custom' ? 'common.apply' : 'history.refresh') }}</button>
      <span v-if="rangeError" role="alert">{{ t('history.invalidRange') }}</span>
      <span v-if="growth && !growth.enabled" class="history-warning">{{ t('history.disabled') }}</span>
    </form>
    <p v-if="error" role="alert">{{ error }}
      <button class="outlined-button" type="button" @click="navigate(path)">{{ t('common.retry') }}</button>
    </p>
    <p v-else-if="!result" role="status">{{ t('history.loading') }}</p>
    <template v-else>
      <SpaceHistoryChart v-if="result.coverage.length" :result="result" />
      <div class="history-coverage">
        <template v-if="result.coverage.length">
          <details v-if="result.coverage.length > 1">
            <summary>{{ t('history.segments', { count: formatCount(result.coverage.length) }) }}</summary>
            <div v-for="period in result.coverage" :key="period.startMs">
              {{ formatDateTime(period.startMs) }} – {{ formatDateTime(period.endMs) }}
            </div>
          </details>
          <span v-else>{{ t('history.coverage') }} {{ formatDateTime(result.coverage[0].startMs) }} – {{ formatDateTime(result.coverage[0].endMs) }}</span>
          <span v-if="result.resolutionMs > 0">{{ t('history.resolution', { minutes: formatCount(result.resolutionMs / 60000) }) }}</span>
          <span v-if="result.partial" class="history-warning">{{ t('history.partial') }}</span>
          <span v-if="result.coarse" class="history-warning">{{ t('history.coarse') }}</span>
        </template>
        <span v-else class="history-warning">{{ t('history.noData') }}</span>
      </div>
      <nav class="space-breadcrumb" :aria-label="t('space.currentDirectory')">
        <template v-for="(crumb, position) in breadcrumbs" :key="crumb.path">
          <span v-if="position > 0" aria-hidden="true">›</span>
          <span v-if="position === breadcrumbs.length - 1" aria-current="location">{{ crumb.name }}</span>
          <button v-else type="button" :title="crumb.path" @click="navigate(crumb.path)">{{ crumb.name }}</button>
        </template>
      </nav>
      <p v-if="result.rows.length" class="history-note">{{ t('history.logicalSize') }}</p>
      <table v-if="result.rows.length" class="results-table history-table">
        <thead><tr>
          <th scope="col">{{ t('history.folder') }}</th>
          <th scope="col" aria-sort="descending" class="sorted">{{ t('history.net') }} <i class="sort-caret descending" aria-hidden="true"></i></th>
          <th v-for="key in columns" :key="key" scope="col">{{ t('history.' + key) }}</th>
        </tr></thead>
        <tbody>
          <tr v-for="row in result.rows.slice(0, rowLimit)" :key="row.path">
            <td>
              <span v-if="row.direct">{{ t('history.direct') }}</span>
              <button v-else type="button" :title="row.path" @click="navigate(row.path)">
                <i class="entry-icon folder" aria-hidden="true"></i>{{ row.name }}
              </button>
            </td>
            <td :class="{ increase: row.added > row.released, decrease: row.added < row.released }"
              :title="formatCount(row.added - row.released) + ' B'">
              {{ row.added > row.released ? '+' : '' }}{{ formatBytes(row.added - row.released) }}
            </td>
            <td v-for="key in columns" :key="key" :title="formatCount(row[key]) + ' B'">{{ formatBytes(row[key]) }}</td>
          </tr>
        </tbody>
      </table>
      <button v-if="result.rows.length > rowLimit" type="button" class="outlined-button history-more"
        @click="rowLimit += 200">{{ t('history.more') }}</button>
      <p v-if="!result.rows.length && result.coverage.length" role="status">{{ t('history.noChanges') }}</p>
    </template>
  </section>
</template>

<style scoped>
.space-history { min-height: 0; overflow: auto; padding: 0 16px 14px; }
.history-controls, .history-controls label, .history-coverage { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.history-controls { padding: 12px 0; }
.history-controls select, .history-controls input {
  height: 30px;
  padding: 0 8px;
  border: 1px solid #c2ccdc;
  border-radius: 6px;
  background: var(--surface);
}
.history-controls input:focus { outline: 1px solid var(--accent); }
.history-coverage { padding: 6px 0 9px; gap: 2px 14px; border-bottom: 1px solid var(--border); }
.history-coverage details { max-height: 100px; overflow: auto; font-variant-numeric: tabular-nums; }
.history-coverage summary { color: var(--accent); cursor: pointer; }
.history-coverage, .history-note, .space-history [role="status"] { color: var(--muted); }
.history-warning, .space-history [role="alert"], .history-table .increase { color: var(--warning); }
.space-breadcrumb { padding: 8px 0 4px; }
.history-note { margin: 2px 0 8px; }
.history-table { min-width: 590px; text-align: right; font-variant-numeric: tabular-nums; }
.history-table th, .history-table td { padding: 0 9px; }
.history-table th:first-child, .history-table td:first-child { width: 26%; text-align: left; padding-left: 9px; }
.history-table .sort-caret { display: inline-block; margin-left: 3px; }
.history-table td:nth-child(2) { font-weight: 600; }
.history-table .decrease { color: #14705a; }
.history-table td button {
  display: block;
  width: 100%;
  padding: 4px 0;
  overflow: hidden;
  border: 0;
  background: transparent;
  color: var(--accent);
  text-overflow: ellipsis;
  white-space: nowrap;
  text-align: left;
}
.history-table td button:hover { text-decoration: underline; }
.history-table td button:focus-visible { outline-offset: -2px; }
.history-more { margin: 8px 0; }
</style>
