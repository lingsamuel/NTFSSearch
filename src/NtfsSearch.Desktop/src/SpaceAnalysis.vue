<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import SpaceVolumePicker from './SpaceVolumePicker.vue'
import SpaceHistory from './SpaceHistory.vue'
import { fileMenuActions, type FileAction, type IndexStatus, type SpaceAnalysisResult, type SpaceEntry,
  type SpaceExclusion, type SpaceHistoryResult, type SpaceVolumeCapacity, type SettingsStatus } from './desktop'
import { formatCount, formatPercent, t } from './localization'
import { layoutSpaceItems } from './space-treemap'
import { moveMenuFocus, useFileMenu } from './file-menu'

const props = defineProps<{
  result?: SpaceAnalysisResult
  visible: boolean
  root: string
  pending: boolean
  error: string
  pathPending: boolean
  pathError: string
  indexStatus?: IndexStatus
  capacities: Record<string, SpaceVolumeCapacity>
  settings?: SettingsStatus
  history?: SpaceHistoryResult
  historyError: string
}>()
const showingHistory = defineModel<boolean>('showingHistory', { required: true })
const emit = defineEmits<{
  view: [root: string, directoryId?: string]
  history: [path: string, fromMs: number, toMs: number]
  path: [value: string]
  close: []
  settings: []
  refreshCapacities: []
  action: [type: FileAction, key: string]
  commandError: [message: string]
  exclude: [item: SpaceEntry]
  restore: [item?: SpaceExclusion]
  details: [requestId: number, directoryIds: string[], manualDirectoryIds: string[], branchIds: string[]]
}>()

interface Tile {
  item: SpaceEntry
  key: string
  level: number
  detailed?: boolean
  preview?: boolean
  ancestors: SpaceEntry[]
  fraction: number
  left: number
  top: number
  width: number
  height: number
}

const map = ref<HTMLDivElement>()
const back = ref<HTMLButtonElement>()
const tileMenu = ref<HTMLDivElement>()
const exclusionPanel = ref<HTMLDivElement>()
const menuItem = ref<SpaceEntry>()
const { label, commands, iconColumn, appIcon, commandIcons, load, finish, showProperties } =
  useFileMenu(message => emit('commandError', message))
const address = ref('')
const addressEdited = ref(false)
const width = ref(0)
const height = ref(0)
const hovered = ref<string>()
const focused = ref<string>()
const detailLevel = ref(2)
const branch = ref<SpaceEntry[]>([])
const folderHeaderHeight = 24
const flashTokens = ref<Record<string, number>>({})
const flashTimers = new Map<string, ReturnType<typeof setTimeout>>()
let flashSequence = 0
let previousClick: { item: SpaceEntry; x: number; y: number; time: number } | undefined
const folder = computed(() => props.result?.folder)
const active = computed(() => drawing.value.tiles.find(tile => tile.key === (hovered.value ?? focused.value)))
const preview = computed(() => branch.value.at(-1))
const expandedIds = computed(() => new Set(branch.value.map(item => item.directoryId!)))
let observer: ResizeObserver | undefined

watch(() => props.pending, pending => {
  if (pending) addressEdited.value = false
})
watch([() => props.result?.requestId, () => folder.value?.path], ([, path]) => {
  if (props.pathError || addressEdited.value) return
  address.value = path ?? ''
}, { immediate: true })

function openAddress() {
  addressEdited.value = false
  emit('path', address.value)
}

const drawing = computed(() => {
  const tiles: Tile[] = []
  const requested = new Set<string>()
  const manual = new Set<string>()
  if (preview.value?.directoryId) manual.add(preview.value.directoryId)
  const current = folder.value
  if (current) {
    const area = { left: 0, top: 0, width: width.value, height: height.value }
    const roots = layoutSpaceItems(current.children, Number(current.bytes), area)
      .map(tile => ({ ...tile, key: itemKey(tile.item), level: 1, ancestors: [] }))
    tiles.push(...roots)
    for (const tile of roots) appendDetails(tile)
  }
  return { tiles, ids: [...requested], manualIds: [...manual] }

  function appendDetails(tile: Tile) {
    const id = tile.item.directoryId
    if (!id) return
    const expanded = expandedIds.value.has(id)
    if (expanded) manual.add(id)
    else {
      if (tile.level >= detailLevel.value || tile.width < 96 || tile.height < 64 || requested.size >= 32) return
      requested.add(id)
    }
    const children = props.result?.details[id]
    if (!children) return
    const area = {
      left: tile.left + 3, top: tile.top + folderHeaderHeight,
      width: tile.width - 6, height: tile.height - folderHeaderHeight - 3,
    }
    const nested = layoutSpaceItems(children, Number(tile.item.bytes), area)
    const minimum = expanded ? 6 : 12
    const ancestors = [...tile.ancestors, tile.item]
    for (const child of nested) {
      if (child.width < minimum || child.height < minimum) continue
      tile.detailed = true
      const next = { ...child, fraction: child.fraction * tile.fraction,
        key: tile.key + '/' + itemKey(child.item), level: tile.level + 1, preview: expanded, ancestors }
      tiles.push(next)
      appendDetails(next)
    }
  }
})

const scene = computed(() => (props.result?.volumeKey ?? '') + '/' + (folder.value?.breadcrumbs.at(-1)?.id ?? ''))
watch(scene, () => {
  previousClick = undefined
  branch.value = []
  hovered.value = focused.value = undefined
  clearFlashes()
  tileMenu.value?.hidePopover()
})
watch(() => props.visible, visible => {
  if (visible) {
    back.value?.focus()
    return
  }
  previousClick = undefined
  hovered.value = focused.value = undefined
  tileMenu.value?.hidePopover()
  exclusionPanel.value?.hidePopover()
  clearFlashes()
}, { flush: 'post' })
watch(() => props.result, result => {
  let entries = result?.folder?.children
  for (const [index, item] of branch.value.entries()) {
    if (entries && !entries.some(entry => entry.directoryId === item.directoryId)
        || result?.details[item.directoryId!] === null) {
      branch.value = branch.value.slice(0, index)
      break
    }
    entries = result?.details[item.directoryId!] ?? undefined
  }
})
watch([() => props.result?.requestId, () => drawing.value.ids.join(','), () => drawing.value.manualIds.join(','),
  () => [...expandedIds.value].join(',')],
  ([requestId, ids, manualIds, branchIds], [previousId, previousIds, previousManualIds]) => {
  if (requestId !== undefined && (ids || manualIds || requestId === previousId && (previousIds || previousManualIds)))
    emit('details', requestId, ids ? ids.split(',') : [], manualIds ? manualIds.split(',') : [], branchIds ? branchIds.split(',') : [])
})
watch([() => props.result, () => drawing.value.tiles], ([result, tiles], [previousResult, previousTiles]) => {
  const item = menuItem.value
  if (item && !tiles.some(tile => tile.item.key === item.key && tile.item.fileReference === item.fileReference
    && tile.item.directoryId === item.directoryId)) tileMenu.value?.hidePopover()
  if (result === previousResult || !result?.activityPaths.length) return
  const previousKeys = new Set(previousTiles.map(tile => tile.key))
  const visibleKeys = new Set(tiles.map(tile => tile.key))
  const targets = new Set<string>()
  for (const path of result.activityPaths) {
    let target = ''
    // 按树图中的路径匹配，目录移动后，原位置的变更仍能在原分支高亮。
    for (const id of path) {
      const key = target ? target + '/' + id : id
      if (!previousKeys.has(key) || !visibleKeys.has(key)) break
      target = key
    }
    if (target) targets.add(target)
  }
  for (const key of targets) {
    clearTimeout(flashTimers.get(key))
    flashTokens.value[key] = ++flashSequence
    flashTimers.set(key, setTimeout(() => {
      delete flashTokens.value[key]
      flashTimers.delete(key)
    }, 450))
  }
})

function clearFlashes() {
  flashTimers.forEach(timer => clearTimeout(timer))
  flashTimers.clear()
  flashTokens.value = {}
}

const message = computed(() => {
  if (props.error) return props.error
  if (props.pending) return t('space.loading')
  if (folder.value?.isEmpty) return t('space.emptyFolder')
  if (folder.value?.bytes === '0') return t('space.zeroBytes')
  if (folder.value) return ''
  if (props.indexStatus?.error || props.indexStatus?.volumes.some(volume => volume.hasError))
    return t('space.indexUnavailable')
  if (props.indexStatus?.collectionCancelled) return t('space.collectionCancelled')
  if (props.indexStatus?.discoveryComplete && !props.indexStatus.volumes.length) return t('index.noVolumes')
  return t('space.waitingForIndex')
})

function itemKey(item: SpaceEntry) {
  return item.directoryId ?? item.key ?? 'other'
}

function sizeAndShare(tile: Tile) {
  return t('space.sizeAndShare', { size: tile.item.sizeText, percent: formatPercent(tile.fraction) })
}

function tileTitle(tile: Tile, includeShare = false) {
  const { item } = tile
  const name = item.key ? item.name : t('space.otherItems', { count: formatCount(item.count) })
  return t('space.tileDetails', { name, size: includeShare ? sizeAndShare(tile) : item.sizeText })
}

function showPopover(element: HTMLElement | undefined, left: number, top: number) {
  if (!element) return
  if (!element.matches(':popover-open')) element.showPopover()
  element.style.left = Math.max(4, Math.min(left, window.innerWidth - element.offsetWidth - 4)) + 'px'
  element.style.top = Math.max(4, Math.min(top, window.innerHeight - element.offsetHeight - 4)) + 'px'
  element.querySelector('button')?.focus({ preventScroll: true })
}

async function openTileMenu(tile: Tile, event: MouseEvent | KeyboardEvent) {
  const item = tile.item
  if (!item.key || props.pending || props.pathPending) return
  if (event instanceof KeyboardEvent && event.key !== 'ContextMenu' && !(event.shiftKey && event.key === 'F10')) return
  event.preventDefault()
  previousClick = undefined
  finish()
  const target = (event.currentTarget as HTMLElement).getBoundingClientRect()
  menuItem.value = item
  await nextTick()
  if (event instanceof MouseEvent && (event.clientX || event.clientY))
    showPopover(tileMenu.value, event.clientX, event.clientY)
  else
    showPopover(tileMenu.value, target.left + 12, target.bottom)
  const volume = props.result?.volumeName
  const reference = item.directoryId ?? item.fileReference
  if (tileMenu.value) load(tileMenu.value, props.settings, item.directoryId ? undefined : item.key,
    volume && reference ? [volume + '|' + reference + '|' + item.key] : [])
}

function closeTileMenu(event: Event) {
  if ((event as ToggleEvent).newState === 'closed') {
    finish()
    menuItem.value = undefined
  }
}

function chooseTileAction(action: FileAction | 'exclude') {
  const item = menuItem.value
  tileMenu.value?.hidePopover()
  if (!item?.key) return
  if (action === 'exclude') emit('exclude', item)
  else emit('action', action, item.key)
}

function toggleExclusions(event: MouseEvent) {
  const panel = exclusionPanel.value
  if (panel?.matches(':popover-open')) {
    panel.hidePopover()
    return
  }
  const button = (event.currentTarget as HTMLElement).getBoundingClientRect()
  showPopover(panel, button.left, button.bottom + 4)
}

function clickTile(tile: Tile, event: MouseEvent) {
  const { item, ancestors } = tile
  if (!item.directoryId) {
    if (item.key) emit('action', 'reveal', item.key)
    return
  }
  branch.value = preview.value?.directoryId === item.directoryId ? ancestors : [...ancestors, item]
  if (event.detail > 0)
    previousClick = { item, x: event.clientX, y: event.clientY, time: event.timeStamp }
}

function completeDoubleClick(event: MouseEvent) {
  const first = previousClick
  previousClick = undefined
  if (!first || event.detail === 0 || !(event.target instanceof Element)) return
  const key = event.target.closest<HTMLElement>('button[data-tile-key]')?.dataset.tileKey
  if (!key) return
  const tile = drawing.value.tiles.find(entry => entry.key === key)
  if (!tile) return
  const sameDirectory = tile.item.directoryId === first.item.directoryId
  const width = props.result?.doubleClickWidth ?? 4
  const height = props.result?.doubleClickHeight ?? 4
  const withinDoubleClick = event.timeStamp - first.time <= (props.result?.doubleClickMilliseconds ?? 500)
    && Math.abs(event.clientX - first.x) <= width / 2
    && Math.abs(event.clientY - first.y) <= height / 2
  // 首击已经展开，第二击可能落在刚显示的子项。只把原位置、原分支内的第二击归给父目录。
  if (sameDirectory ? event.detail > 1
    : withinDoubleClick && tile.ancestors.some(item => item.directoryId === first.item.directoryId)) {
    event.stopPropagation()
    enterFolder(first.item)
  }
}

function enterFolder(item: SpaceEntry) {
  if (!item.directoryId) return
  previousClick = undefined
  emit('view', props.root, item.directoryId)
}

function detailShortcut(event: KeyboardEvent) {
  if (showingHistory.value || !event.ctrlKey || event.target instanceof HTMLInputElement) return
  if (event.key !== '+' && event.key !== '=' && event.key !== '-') return
  event.preventDefault()
  detailLevel.value = Math.max(1, Math.min(3, detailLevel.value + (event.key === '-' ? -1 : 1)))
}

onMounted(() => {
  observer = new ResizeObserver(([entry]) => {
    // 隐藏时沿用上次的尺寸，保留排版和已请求的子目录。
    if (!props.visible || showingHistory.value) return
    width.value = entry.contentRect.width
    height.value = entry.contentRect.height
  })
  if (map.value) observer.observe(map.value)
  back.value?.focus()
})
onBeforeUnmount(() => {
  observer?.disconnect()
  clearFlashes()
})
</script>

<template>
  <section class="space-workspace" :class="{ historical: showingHistory }" :aria-label="t('common.spaceAnalysis')" @keydown="detailShortcut">
    <header class="space-toolbar">
      <button ref="back" type="button" class="outlined-button" :aria-label="t('space.backToSearch')" @click="emit('close')">{{ t('space.backToSearch') }}</button>
      <SpaceVolumePicker :roots="result?.roots ?? []" :root="root" :visible="visible" :capacities="capacities"
        :settings="settings" @select="emit('view', $event)" @open="emit('refreshCapacities')" />
      <div class="space-views" role="group" :aria-label="t('common.spaceAnalysis')">
        <button type="button" :aria-pressed="!showingHistory" @click="showingHistory = false">{{ t('space.currentUsage') }}</button>
        <button type="button" :aria-pressed="showingHistory" :disabled="!root || pathPending || (pending && !showingHistory)"
          @click="showingHistory = true">{{ t('space.history') }}</button>
      </div>
      <div v-if="!showingHistory" class="space-level-control">
        <select v-model.number="detailLevel" class="scope-select space-level" :aria-label="t('space.detailLevel')">
          <option v-for="level in 3" :key="level" :value="level">{{ t('space.detailLevelOption', { level: formatCount(level) }) }}</option>
        </select>
        <span class="chevron up flipped" aria-hidden="true"></span>
      </div>
      <button v-if="!showingHistory && result?.exclusions.length" type="button" class="outlined-button"
        :disabled="pending || pathPending" popovertarget="space-exclusions" @click.prevent="toggleExclusions">
        {{ t('space.excludedCount', { count: formatCount(result.exclusions.length) }) }}
      </button>
      <span v-if="!showingHistory && folder && !pending" class="space-total">{{ t('space.logicalSize') }} <strong>{{ folder.sizeText }}</strong></span>
      <button type="button" class="outlined-button space-settings" @click="emit('settings')">{{ t('common.settings') }}</button>
    </header>
    <SpaceHistory v-if="showingHistory" :result="history" :error="historyError" :root="root" :growth="settings?.growth" :visible="visible"
      @query="(path, from, to) => emit('history', path, from, to)" />
    <form v-show="!showingHistory" class="space-address" @submit.prevent="openAddress">
      <div class="space-address-field">
        <input v-model="address" type="text" :aria-label="t('space.folderPath')" :placeholder="t('space.folderPathPlaceholder')"
          autocomplete="off" spellcheck="false" :aria-invalid="!!pathError"
          :aria-describedby="pathError || pathPending ? 'space-path-feedback' : undefined" @input="addressEdited = true">
        <button type="submit" class="outlined-button" :disabled="!address.trim()">{{ t('file.open') }}</button>
      </div>
      <div v-if="pathError || pathPending" id="space-path-feedback" class="space-path-feedback" :role="pathError ? 'alert' : 'status'">
        {{ pathError || t('space.locatingFolder') }}
      </div>
    </form>
    <nav v-show="!showingHistory" class="space-breadcrumb" :aria-label="t('space.currentDirectory')">
      <template v-for="(crumb, position) in pending ? [] : folder?.breadcrumbs" :key="crumb.id">
        <span v-if="position > 0" aria-hidden="true">›</span>
        <span v-if="position === (folder?.breadcrumbs.length ?? 0) - 1" aria-current="location">{{ crumb.name }}</span>
        <button v-else type="button" :title="crumb.name" @click="emit('view', root, crumb.id)">{{ crumb.name }}</button>
      </template>
    </nav>
    <div v-show="!showingHistory" ref="map" class="space-map" :aria-busy="pending" @click.capture="completeDoubleClick">
      <div v-if="message" class="space-message" :role="error ? 'alert' : 'status'">
        <span>{{ message }}</span>
        <button v-if="error && root" type="button" class="outlined-button"
          @click="emit('view', root, folder?.breadcrumbs.at(-1)?.id)">{{ t('common.retry') }}</button>
      </div>
      <template v-else>
        <button v-for="tile in drawing.tiles" :key="tile.key" type="button" class="space-tile"
          :data-tile-key="tile.key"
          :class="{ directory: tile.item.directoryId, others: !tile.item.key, nested: tile.level > 1, preview: tile.preview,
            expanded: tile.item.directoryId && expandedIds.has(tile.item.directoryId), detailed: tile.detailed }"
          :aria-disabled="!tile.item.key"
          :aria-expanded="tile.item.directoryId ? expandedIds.has(tile.item.directoryId) : undefined"
          :title="tileTitle(tile)" :aria-label="tileTitle(tile, true)" :style="{
            left: tile.left + 'px', top: tile.top + 'px', width: tile.width + 'px', height: tile.height + 'px',
          }" @mouseenter="hovered = tile.key" @mouseleave="hovered = undefined"
          @focus="focused = tile.key" @blur="focused = undefined" @click="clickTile(tile, $event)"
          @contextmenu.prevent="openTileMenu(tile, $event)" @keydown="openTileMenu(tile, $event)"
          @keydown.enter="tile.item.directoryId && ($event.preventDefault(), enterFolder(tile.item))">
          <template v-if="tile.width >= 32 && tile.height >= 23">
            <span class="space-tile-name">
              <span>{{ tile.item.key ? tile.item.name : t('space.other') }}</span>
              <small v-if="tile.detailed && tile.width >= 128">{{ sizeAndShare(tile) }}</small>
            </span>
            <small v-if="tile.height >= 42 && tile.width >= 47 && !tile.detailed">{{ sizeAndShare(tile) }}</small>
          </template>
        </button>
        <template v-for="tile in drawing.tiles" :key="'flash/' + tile.key">
          <div v-if="flashTokens[tile.key]"
            :key="flashTokens[tile.key]" class="space-flash" aria-hidden="true"
            :style="{ left: tile.left + 'px', top: tile.top + 'px', width: tile.width + 'px', height: tile.height + 'px' }"></div>
        </template>
      </template>
    </div>
    <footer v-show="!showingHistory" class="space-details">
      <span v-if="active && !pending && !error" :title="tileTitle(active)">{{ tileTitle(active, true) }}</span>
      <span v-if="folder?.unknownFiles && !pending" class="space-unknown">
        {{ t('space.unknownFiles', { count: formatCount(folder.unknownFiles) }) }}
      </span>
    </footer>
    <div ref="tileMenu" class="file-menu item-menu space-popover" popover role="group" :aria-label="t('file.actions')"
      :class="{ extended: settings?.showDefaultApp || settings?.showExplorerCommands, 'with-icons': iconColumn }"
      @beforetoggle="closeTileMenu" @keydown="moveMenuFocus">
      <template v-if="menuItem">
        <button v-for="action in fileMenuActions" :key="action.type" type="button" @click="chooseTileAction(action.type)">
          <span :title="label(action)">{{ label(action) }}</span>
          <img v-if="action.type === 'open' && appIcon" :src="appIcon" alt="" draggable="false">
        </button>
        <button v-if="!menuItem.directoryId" type="button" @click="chooseTileAction('openWith')">{{ t('file.openWith') }}</button>
        <button type="button" @click="chooseTileAction('exclude')">{{ t('space.exclude') }}</button>
        <button type="button" @click="showProperties(); tileMenu?.hidePopover()">{{ t('file.properties') }}</button>
        <div v-if="commands.length" class="explorer-commands" role="group">
          <button v-for="[id, name] in commands" :key="id" type="button" :title="name"
            @click="finish(id); tileMenu?.hidePopover()">
            <span>{{ name }}</span>
            <img v-if="commandIcons[id]" :src="commandIcons[id]" alt="" draggable="false">
          </button>
        </div>
      </template>
    </div>
    <div v-if="result?.exclusions.length" id="space-exclusions" ref="exclusionPanel"
      class="file-menu space-popover space-exclusions" popover role="group" :aria-label="t('space.exclusions')">
      <ul>
        <li v-for="item in result.exclusions" :key="item.volumeKey + '/' + item.key">
          <span :title="item.path">{{ item.path }}</span>
          <button type="button" :aria-label="t('space.restoreItem', { path: item.path })" @click="emit('restore', item)">{{ t('space.restore') }}</button>
        </li>
      </ul>
      <button type="button" @click="emit('restore')">{{ t('space.restoreAll') }}</button>
    </div>
  </section>
</template>

<style scoped>
.space-workspace {
  grid-row: 1 / -1;
  display: grid;
  grid-template-rows: auto auto 36px minmax(0, 1fr) 34px;
  min-width: 0;
  min-height: 0;
}

.space-workspace.historical { grid-template-rows: auto minmax(0, 1fr); }
.space-views {
  display: inline-flex;
  overflow: hidden;
  border: 1px solid #c2ccdc;
  border-radius: 7px;
  background: var(--surface);
}
.space-views button { border: 0; padding: 0 11px; background: transparent; }
.space-views button + button { border-left: 1px solid var(--border); }
.space-views button[aria-pressed="true"] { color: #1c409f; background: #dce8ff; font-weight: 600; }
.space-views button:hover:enabled { background: var(--accent-quiet); }
.space-views button:disabled { color: var(--muted); }
.space-views button:focus-visible { outline-offset: -2px; }
.space-toolbar .space-views button { height: 37px; }
.space-toolbar .space-settings { margin-left: auto; }
.space-total + .space-settings { margin-left: 0; }

.space-toolbar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 10px;
  padding: 13px 16px;
  border-bottom: 1px solid var(--border);
  background: var(--chrome);
}
.space-toolbar button { height: 39px; white-space: nowrap; }
.space-level-control { position: relative; display: flex; align-items: center; }
.space-level { appearance: none; min-width: 94px; padding-right: calc(var(--scope-select-padding) + 18px); }
.space-level-control .chevron {
  position: absolute;
  right: calc(var(--scope-select-padding) + 1px);
  pointer-events: none;
}
.space-total { margin-left: auto; white-space: nowrap; color: var(--muted); }
.space-total strong { margin-left: 6px; color: #192538; font-variant-numeric: tabular-nums; }

.space-address { padding: 8px 16px 0; }
.space-address-field { display: flex; gap: 8px; }
.space-address-field input {
  flex: 1;
  min-width: 0;
  padding: 5px 9px;
  border: 1px solid #c2ccdc;
  border-radius: 6px;
  background: var(--surface);
}
.space-address-field input:focus { outline: 1px solid var(--accent); }
.space-address-field button { flex: none; }
.space-path-feedback { margin-top: 4px; color: var(--muted); }
.space-path-feedback[role="alert"] { color: var(--warning); }

.space-map { position: relative; margin: 0 16px; overflow: hidden; background: #f5f7fb; border-radius: 6px; }
.space-message { height: 100%; display: grid; place-content: center; justify-items: center; gap: 9px; color: var(--muted); }
.space-message[role="alert"] { color: var(--warning); }
.space-tile {
  position: absolute;
  display: grid;
  align-content: start;
  gap: 1px;
  min-width: 0;
  padding: 0;
  overflow: hidden;
  border: 0;
  border-radius: 3px;
  background: #dcece8;
  box-shadow: inset 0 0 0 1px #f5f7fb;
  color: #1f4942;
  text-align: left;
}
.space-tile.directory { background: #dce6ff; color: #223e84; font-weight: 600; }
.space-tile.directory.nested { background: #cddcff; }
.space-tile.expanded { background: #c5d7ff; }
.space-tile.preview:not(.directory):not(.others) { background: #c3e6dd; }
.space-tile.others { background: #e6ebf3; color: #4e5b71; cursor: default; }
.space-tile:hover { filter: brightness(.96); }
.space-tile:focus-visible { outline-offset: -2px; }
.space-flash {
  position: absolute;
  z-index: 2;
  pointer-events: none;
  border-radius: 3px;
  box-shadow: inset 0 0 0 3px #e89e20;
  background: #ffd88055;
  animation: space-activity 450ms ease-out both;
}
@keyframes space-activity { from { opacity: 1; } to { opacity: 0; } }
@media (prefers-reduced-motion: reduce) { .space-flash { animation: none; } }
.space-tile span, .space-tile small, .space-details span { overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.space-tile-name, .space-tile small { margin: 0 6px; pointer-events: none; }
.space-tile-name { display: flex; align-items: center; gap: 3px; margin-top: 4px; }
.space-tile-name small { flex: none; margin: 0 0 0 auto; }
.space-tile small { font-weight: 400; font-variant-numeric: tabular-nums; }
.space-details { display: flex; align-items: center; gap: 10px; padding: 0 16px; min-width: 0; color: var(--muted); }
.space-unknown { margin-left: auto; color: var(--warning); }

.space-popover { margin: 0; inset: auto; color: inherit; }
.space-popover:not(:popover-open) { display: none; }
.space-exclusions { width: min(420px, calc(100vw - 8px)); }
.space-exclusions ul { margin: 0; padding: 0; list-style: none; max-height: min(300px, 55vh); overflow: auto; }
.space-exclusions li { display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 2px 5px 2px 8px; }
.space-exclusions li span { overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.space-exclusions li button { flex: none; }
.space-exclusions > button { border-top: 1px solid var(--border); }
</style>
