<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { type SettingsChange, type SettingsRequest, type SettingsStatus, type SettingsTab } from './desktop'
import { availableLanguages, t } from './localization'

const props = defineProps<{
  status?: SettingsStatus
  pending: boolean
  connected: boolean
  error: string
}>()
const emit = defineEmits<{ close: []; request: [request: SettingsRequest] }>()
const tab = defineModel<SettingsTab>('tab', { required: true })
const settingsScroll = ref<HTMLDivElement>()
const settingsTabs = [
  { id: 'general', label: 'settings.general', title: 'general-settings-title' },
  { id: 'search', label: 'common.search', title: 'search-settings-title' },
  { id: 'index', label: 'settings.index', title: 'index-settings-title' },
  { id: 'space', label: 'common.spaceAnalysis', title: 'space-settings-title' },
  { id: 'service', label: 'settings.searchService', title: 'service-settings-title' },
] as const
const tabs = computed(() => props.status?.searchServiceAvailable ? settingsTabs : settingsTabs.slice(0, -1))

const back = ref<HTMLButtonElement>()
const menuOptions = [
  { key: 'showDefaultApp', name: 'show-default-app' },
  { key: 'showExplorerCommands', name: 'show-explorer-commands' },
  { key: 'showMenuIcons', name: 'show-menu-icons' },
] as const
const indexMetadataOptions = [
  { key: 'indexCreationTime', name: 'index-creation-time', label: 'settings.indexCreationTime' },
  { key: 'indexModifiedTime', name: 'index-modified-time', label: 'settings.indexModifiedTime' },
  { key: 'indexFileSize', name: 'index-file-size', label: 'settings.indexFileSize' },
] as const
const recordingFields = ['perVolumeMiB', 'limitMiB', 'bucketMinutes', 'sampleMinutes'] as const
const archiveFields = ['writeMinutes', 'days', 'diskMiB'] as const
type NumberField = 'port' | typeof recordingFields[number] | typeof archiveFields[number]
const editing = ref<{ key: NumberField; value: string }>()
const invalid = ref<NumberField>()
const copyFeedback = ref<{ value: string; message: string }>()
const commands = computed(() => Object.entries(props.status?.explorerCommands ?? {})
  .sort(([, a], [, b]) => a.label.localeCompare(b.label)))
const busy = computed(() => props.pending || !props.status)
const serviceState = computed(() => {
  if (!props.connected) return t('settings.serviceUnavailable')
  if (!props.status) return t('settings.serviceReading')
  if (props.pending) return t('settings.serviceBusy')
  if (props.status.running) return t('settings.serviceRunning')
  return t(props.status.enabled ? 'settings.serviceStopped' : 'settings.serviceDisabled')
})
const error = computed(() => invalid.value === 'port' ? t('settings.portError')
  : invalid.value ? t('backend.history.invalidSettings')
  : props.error || (!busy.value && props.status?.error) || '')
const mcp = computed(() => props.connected && props.status?.running && props.status.address
  ? `${props.status.address}/mcp` : '')
const curl = computed(() => props.status?.address
  ? String.raw`curl -sS --json '{"text":"C:\\Windows\\explorer.exe","limit":1}' ${props.status.address}/v1/search`
  : '')

watch([curl, mcp], () => { copyFeedback.value = undefined })
watch(tab, () => {
  commitNumber()
  invalid.value = undefined
  if (settingsScroll.value) settingsScroll.value.scrollTop = 0
})
watch(tabs, available => {
  if (!available.some(item => item.id === tab.value)) tab.value = 'general'
})

function navigateTabs(event: KeyboardEvent) {
  const buttons = Array.from((event.currentTarget as HTMLElement).querySelectorAll('button'))
  const current = buttons.indexOf(event.target as HTMLButtonElement)
  let next: number
  switch (event.key) {
    case 'ArrowRight': next = (current + 1) % buttons.length; break
    case 'ArrowLeft': next = (current + buttons.length - 1) % buttons.length; break
    case 'Home': next = 0; break
    case 'End': next = buttons.length - 1; break
    default: return
  }
  event.preventDefault()
  tab.value = tabs.value[next].id
  buttons[next].focus()
}

function apply(changes: SettingsChange) {
  emit('request', { type: 'applySettings', ...changes })
}

function checked(event: Event) {
  return (event.target as HTMLInputElement).checked
}

function inputValue(event: Event) {
  return (event.target as HTMLInputElement | HTMLSelectElement).value
}

function editNumber(key: NumberField, event: Event) {
  invalid.value = undefined
  editing.value = { key, value: inputValue(event) }
}

// 数字可能只输入了一半，回车、失焦或离开设置时才提交，避免逐位重启监听。
function commitNumber() {
  const status = props.status
  if (!editing.value || !status) return
  const { key, value } = editing.value
  editing.value = undefined
  const number = Number(value)
  if (!Number.isInteger(number) || number < 1 || number > (key === 'port' ? 65535 : 2147483647)) {
    invalid.value = key
    return
  }
  if (key === 'port') {
    if (number !== status.port) apply({ port: number })
  } else if (number !== status.growth[key]) {
    apply({ growth: { [key]: number } })
  }
}

async function copy(value: string, success: string) {
  try {
    await navigator.clipboard.writeText(value)
    copyFeedback.value = { value, message: success }
  } catch {
    copyFeedback.value = { value, message: 'settings.copyFailed' }
  }
}

function focusBack() {
  back.value?.focus()
}

defineExpose({ focusBack, commitNumber })
</script>

<template>
  <section class="settings-workspace" aria-labelledby="settings-title" @keydown.esc.stop="emit('close')">
    <header class="settings-toolbar">
      <button ref="back" type="button" class="outlined-button" @click="emit('close')">{{ t('common.back') }}</button>
      <h1 id="settings-title">{{ t('common.settings') }}</h1>
    </header>
    <div class="settings-tabs" role="tablist" :aria-label="t('settings.tabs')" @keydown="navigateTabs">
      <button v-for="item in tabs" :id="item.title" :key="item.id" type="button" role="tab"
        :aria-controls="`settings-panel-${item.id}`" :aria-selected="tab === item.id"
        :tabindex="tab === item.id ? 0 : -1" @click="tab = item.id">{{ t(item.label) }}</button>
    </div>
    <div ref="settingsScroll" class="settings-scroll">
      <div class="settings-content" :aria-busy="busy">
        <fieldset v-if="status" :disabled="!connected">
          <section v-show="tab === 'general'" id="settings-panel-general" role="tabpanel" aria-labelledby="general-settings-title">
            <label class="settings-select">
              {{ t('settings.language') }}
              <select :value="status.language" @change="apply({ language: inputValue($event) })" name="language">
                <option value="auto">{{ t('settings.followSystem') }}</option>
                <option v-for="option in availableLanguages" :key="option.code" :value="option.code" :lang="option.code">{{ option.name }}</option>
              </select>
            </label>
            <label v-for="option in menuOptions" :key="option.key" class="settings-toggle">
              <input :name="option.name" type="checkbox" :checked="status[option.key]"
                @change="apply({ [option.key]: checked($event) })">{{ t('settings.' + option.key) }}
            </label>
            <section class="settings-commands" aria-labelledby="shell-commands-title">
              <h3 id="shell-commands-title">{{ t('settings.shellCommands') }}</h3>
              <p class="settings-note">{{ t(commands.length ? 'settings.shellCommandsNote' : 'settings.shellCommandsEmpty') }}</p>
              <label v-for="[key, command] in commands" :key="key" class="settings-toggle">
                <input type="checkbox" name="shell-command" :value="key" :checked="command.enabled"
                  @change="apply({ explorerCommands: { [key]: { ...command, enabled: checked($event) } } })">
                <span>{{ command.label }}</span>
              </label>
            </section>
          </section>
          <section v-show="tab === 'search'" id="settings-panel-search" role="tabpanel" aria-labelledby="search-settings-title">
            <label class="settings-toggle">
              <input :checked="status.searchDirectorySizes" @change="apply({ searchDirectorySizes: checked($event) })" name="search-directory-sizes" type="checkbox"
                :disabled="!status.indexFileSize"
                :aria-describedby="!status.indexFileSize ? 'folder-size-note' : undefined">{{ t('settings.searchDirectorySizes') }}
            </label>
            <p v-if="!status.indexFileSize" id="folder-size-note" class="settings-note">
              {{ t('settings.folderSizeRequiresIndex') }}
            </p>
          </section>
          <section v-show="tab === 'index'" id="settings-panel-index" role="tabpanel" aria-labelledby="index-settings-title">
            <label class="settings-toggle">
              <input :checked="!status.skipExitIndexSave" @change="apply({ skipExitIndexSave: !checked($event) })" name="save-exit-index" type="checkbox">{{ t('settings.saveExitIndex') }}
            </label>
            <label class="settings-toggle">
              <input :checked="status.precomputeSort" @change="apply({ precomputeSort: checked($event) })" name="precompute-sort" type="checkbox"
                aria-describedby="precompute-sort-note">{{ t('settings.precomputeSort') }}
            </label>
            <p id="precompute-sort-note" class="settings-note">{{ t('settings.precomputeSortNote') }}</p>
            <p class="settings-note index-settings-note">{{ t('settings.indexRestartNote') }}</p>
            <label v-for="option in indexMetadataOptions" :key="option.key" class="settings-toggle">
              <input :checked="status[option.key]" @change="apply({ [option.key]: checked($event) })" :name="option.name" type="checkbox"
                :aria-describedby="option.key === 'indexFileSize' ? 'index-file-size-note' : undefined">{{ t(option.label) }}
            </label>
            <p id="index-file-size-note" class="settings-note">
              {{ t('settings.indexFileSizeNote') }}
            </p>
          </section>
          <section v-show="tab === 'space'" id="settings-panel-space" role="tabpanel" aria-labelledby="space-settings-title">
            <label class="settings-toggle">
              <input :checked="status.showSpaceVolumeCapacity" @change="apply({ showSpaceVolumeCapacity: checked($event) })" name="show-space-volume-capacity" type="checkbox">{{ t('settings.showVolumeCapacity') }}
            </label>
            <label class="settings-select settings-capacity-display">
              {{ t('settings.capacityDisplay') }}
              <select :value="status.spaceVolumeShowFree ? 'free' : 'used'"
                @change="apply({ spaceVolumeShowFree: inputValue($event) === 'free' })" name="space-volume-display" :disabled="!status.showSpaceVolumeCapacity">
                <option value="used">{{ t('settings.usedSpace') }}</option>
                <option value="free">{{ t('settings.freeSpace') }}</option>
              </select>
            </label>
            <label class="settings-toggle">
              <input :checked="status.spaceVolumeCapacityBar" @change="apply({ spaceVolumeCapacityBar: checked($event) })" name="space-volume-capacity-bar" type="checkbox"
                :disabled="!status.showSpaceVolumeCapacity">{{ t('settings.capacityBar') }}
            </label>
            <div v-for="group in ['enabled', 'archive'] as const" :key="group" class="growth-group">
              <label class="settings-toggle">
                <input :checked="status.growth[group]" @change="apply({ growth: { [group]: checked($event) } })"
                  :name="'growth-' + group" type="checkbox">{{ t('settings.growth.' + group) }}
              </label>
              <p class="settings-note">{{ t('settings.growth.' + group + 'Note') }}</p>
              <div class="growth-fields">
                <label v-for="key in group === 'enabled' ? recordingFields : archiveFields" :key="key" class="settings-port">
                  {{ t('settings.growth.' + key) }}
                  <input :value="editing?.key === key ? editing.value : status.growth[key]" :name="'growth-' + key"
                    type="number" min="1" max="2147483647" step="1" required
                    :aria-invalid="invalid === key || undefined" :aria-describedby="invalid === key ? 'settings-error' : undefined"
                    @input="editNumber(key, $event)" @blur="commitNumber" @keydown.enter.prevent="commitNumber">
                </label>
              </div>
            </div>
          </section>
          <section v-if="status?.searchServiceAvailable" v-show="tab === 'service'" id="settings-panel-service"
            class="settings-service" role="tabpanel" aria-labelledby="service-settings-title">
            <label class="settings-toggle"><input :checked="status.enabled" @change="apply({ enabled: checked($event) })" name="search-service-enabled" type="checkbox">{{ t('settings.enableSearchService') }}</label>
            <label class="settings-port">
              {{ t('settings.port') }}
              <input :value="editing?.key === 'port' ? editing.value : status.port" type="number" min="1" max="65535" step="1" required
                :aria-invalid="invalid === 'port' || undefined" :aria-describedby="invalid === 'port' ? 'settings-error' : undefined"
                @input="editNumber('port', $event)" @blur="commitNumber" @keydown.enter.prevent="commitNumber">
            </label>
            <button type="button" class="outlined-button" :disabled="!status?.enabled" @click="emit('request', { type: 'restartSearchService' })">{{ t('settings.restartService') }}</button>
            <dl class="settings-status">
              <dt>{{ t('settings.serviceStatus') }}</dt><dd role="status">{{ serviceState }}</dd>
              <dt>{{ t('settings.serviceAddress') }}</dt><dd>{{ status?.address ?? '—' }}</dd>
            </dl>
            <p v-if="status?.portOverridden" class="settings-note">{{ t('settings.portOverridden') }}</p>
            <section class="settings-example" aria-labelledby="mcp-title">
              <h3 id="mcp-title">{{ t('settings.mcpAddress') }}</h3>
              <div v-if="mcp" class="settings-command">
                <pre><code>{{ mcp }}</code></pre>
                <button type="button" class="outlined-button" @click="copy(mcp, 'settings.mcpCopied')">{{ t('settings.copyMcp') }}</button>
              </div>
              <p v-else class="settings-note">{{ t('settings.mcpUnavailable') }}</p>
              <p v-if="copyFeedback?.value === mcp" class="settings-note" role="status">{{ t(copyFeedback.message) }}</p>
            </section>
            <section v-if="curl" class="settings-example" aria-labelledby="curl-example-title">
              <h3 id="curl-example-title">{{ t('settings.queryExample') }}</h3>
              <div class="settings-command">
                <pre><code>{{ curl }}</code></pre>
                <button type="button" class="outlined-button" @click="copy(curl, 'settings.exampleCopied')">{{ t('settings.copyExample') }}</button>
              </div>
              <p class="settings-note">{{ t('settings.queryExampleNote') }}</p>
              <p v-if="copyFeedback?.value === curl" class="settings-note" role="status">{{ t(copyFeedback.message) }}</p>
            </section>
          </section>
        </fieldset>
      </div>
    </div>
    <footer v-if="status?.indexRestartRequired || error" class="settings-footer">
      <div class="settings-feedback">
        <p v-if="status?.indexRestartRequired" class="settings-note" role="status">{{ t('settings.indexRestartRequired') }}</p>
        <p v-if="error" id="settings-error" class="settings-error" role="alert">{{ error }}</p>
      </div>
    </footer>
  </section>
</template>

<style scoped>
.settings-workspace {
  position: absolute;
  inset: 0;
  display: flex;
  flex-direction: column;
  background: var(--surface);
}
.settings-toolbar {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 13px 16px;
  border-bottom: 1px solid var(--border);
  background: var(--chrome);
}
.settings-toolbar button { height: 39px; }
.settings-toolbar h1 { margin: 0; font-size: 15px; }
.settings-tabs {
  display: flex;
  overflow-x: auto;
  gap: 4px;
  padding: 0 16px;
  border-bottom: 1px solid var(--border);
}
.settings-tabs button {
  padding: 10px 12px 8px;
  border: 0;
  border-bottom: 2px solid transparent;
  background: transparent;
  white-space: nowrap;
}
.settings-tabs button:hover { background: var(--accent-quiet); }
.settings-tabs button[aria-selected="true"] { border-bottom-color: var(--accent); color: var(--accent); font-weight: 600; }
.settings-tabs button:focus-visible { outline-offset: -2px; }
.settings-scroll { flex: 1; overflow: auto; }
.settings-content { max-width: 820px; padding: 20px 16px; }
.settings-content fieldset { min-width: 0; margin: 0; padding: 0; border: 0; }
.settings-toggle, .settings-port, .settings-select { display: flex; align-items: center; gap: 8px; }
.settings-select { flex-wrap: wrap; }
.settings-select + .settings-toggle, .settings-toggle + .settings-toggle { margin-top: 7px; }
.settings-note.index-settings-note { margin: 12px 0 7px; }
.settings-port, .settings-capacity-display { margin: 12px 0; }
.settings-toggle input { accent-color: var(--accent); }
.settings-port input, .settings-select select {
  max-width: 100%;
  padding: 4px 8px;
  border: 1px solid #c2ccdc;
  border-radius: 5px;
  background: var(--surface);
  font-variant-numeric: tabular-nums;
}
.settings-port input { width: 104px; }
.growth-group { margin-top: 16px; padding-top: 14px; border-top: 1px solid var(--border); }
.growth-group .settings-toggle { font-weight: 600; }
.growth-fields {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(320px, 100%), 1fr));
  gap: 8px 28px;
  margin-top: 10px;
}
.growth-fields label { justify-content: space-between; margin: 0; }
.settings-port input[aria-invalid="true"] { border-color: var(--warning); }
.settings-select select:disabled { color: var(--muted); }
.settings-port input:focus { outline: 1px solid var(--accent); }
.settings-status { display: grid; grid-template-columns: auto 1fr; gap: 4px 12px; margin: 16px 0 0; }
.settings-status dt, .settings-note { color: var(--muted); }
.settings-status dd { margin: 0; font-variant-numeric: tabular-nums; }
.settings-note, .settings-error { margin: 5px 0 0; }
.settings-error { color: var(--warning); }
.settings-footer {
  padding: 10px 16px;
  border-top: 1px solid var(--border);
  background: var(--chrome);
}

.settings-feedback p { margin: 0; }
.settings-feedback p + p { margin-top: 4px; }
.settings-commands, .settings-example { margin-top: 18px; padding-top: 14px; border-top: 1px solid var(--border); }
.settings-commands span { overflow-wrap: anywhere; }
.settings-commands .settings-note { margin-bottom: 10px; }
.settings-commands h3, .settings-example h3 { margin: 0 0 7px; font-size: 13px; }
.settings-command { display: flex; align-items: center; gap: 8px; }
.settings-command pre {
  flex: 1;
  overflow-x: auto;
  margin: 0;
  padding: 6px 8px;
  border: 1px solid var(--border);
  border-radius: 5px;
  background: var(--chrome);
  font: 12px/1.5 Consolas, monospace;
}
.settings-command button { flex: none; }
</style>
