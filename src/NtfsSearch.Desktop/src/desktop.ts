import { invoke } from '@tauri-apps/api/core'
import { listen } from '@tauri-apps/api/event'

export type SortField = 0 | 1 | 2 | 3
export interface AdvancedSearchCriteria {
  createdFrom?: string
  createdThrough?: string
  modifiedFrom?: string
  modifiedThrough?: string
  minSizeBytes?: string
  maxSizeBytes?: string
  extensions?: string[]
}

export type FileAction = 'open' | 'openWith' | 'reveal' | 'copy'
export const fileMenuActions = [
  { type: 'open', label: 'file.open', shortcut: 'file.shortcutEnter' },
  { type: 'reveal', label: 'file.reveal' },
  { type: 'copy', label: 'file.copyPath', shortcut: 'file.shortcutCopyPath' },
] as const

export interface SearchRow {
  key: string
  identity: string
  extension: string
  name: string
  fullPath: string
  matchRanges: number[]
  isDirectory: boolean
  sizeText: string
  sizeBytesText: string | null
  sizeHint: string | null
  modifiedText: string
}

export interface SearchResult {
  type: 'result'
  requestId: number
  userInitiated: boolean
  total: number
  offset: number
  pageSize: number
  userMilliseconds: number | null
  volumesReady: number
  directorySortPending: boolean
  directorySortFailed: boolean
  rows: SearchRow[]
}

export interface IndexStatus {
  type: 'status'
  volumes: { root: string; message: string; hasError: boolean }[]
  indexed: number
  volumesReady: number
  active: number
  scanLimit: number | null
  refreshing: boolean
  discoveryComplete: boolean
  collectionCancelled: boolean
  skipExitIndexSave: boolean
  indexCreationTime: boolean
  indexModifiedTime: boolean
  indexFileSize: boolean
  growthCache: { usedBytes: number; limitBytes: number; archiveError: string | null } | null
  progress: string | null
  error: string | null
}

export interface SpaceExclusion {
  volumeKey: string
  path: string
  key: string
}

export interface SpaceEntry {
  directoryId: string | null
  fileReference: string | null
  name: string
  count: number
  key: string | null
  bytes: string
  sizeText: string
}

export interface SpaceAnalysisResult {
  type: 'spaceAnalysis'
  requestId: number
  roots: string[]
  root: string | null
  volumeKey: string | null
  volumeName: string | null
  error: string | null
  doubleClickMilliseconds: number
  doubleClickWidth: number
  doubleClickHeight: number
  detailId: number
  details: Record<string, SpaceEntry[] | null>
  activityPaths: string[][]
  exclusionRevision: number
  exclusions: SpaceExclusion[]
  folder: {
    path: string
    breadcrumbs: { id: string; name: string }[]
    bytes: string
    sizeText: string
    unknownFiles: number
    isEmpty: boolean
    children: SpaceEntry[]
  } | null
}

export interface SpaceVolumeCapacity {
  usedFraction: number
  usedText: string
  freeText: string
  totalText: string
}

export interface SpaceVolumeSettings {
  showSpaceVolumeCapacity: boolean
  spaceVolumeShowFree: boolean
  spaceVolumeCapacityBar: boolean
}

export const defaultSpaceVolumeSettings: SpaceVolumeSettings = {
  showSpaceVolumeCapacity: true, spaceVolumeShowFree: false, spaceVolumeCapacityBar: true,
}

export interface SpaceHistoryResult {
  type: 'spaceHistory'
  requestId: number
  root: string
  path: string
  fromMs: number
  toMs: number
  error: string | null
  partial: boolean
  coarse: boolean
  resolutionMs: number
  coverage: { startMs: number; endMs: number }[]
  samples: { timeMs: number; freeBytes: number }[]
  rows: { name: string; path: string; added: number; released: number; movedIn: number; movedOut: number; direct: boolean }[]
}

export type SettingsTab = 'general' | 'search' | 'index' | 'space' | 'service'

interface IndexSettings {
  precomputeSort: boolean
  indexCreationTime: boolean
  indexModifiedTime: boolean
  indexFileSize: boolean
}

export type ExplorerCommands = Record<string, { label: string; enabled: boolean }>

export interface SettingsStatus extends IndexSettings, SpaceVolumeSettings {
  type: 'settingsStatus'
  growth: {
    enabled: boolean; archive: boolean; perVolumeMiB: number; limitMiB: number; days: number; diskMiB: number
    bucketMinutes: number; sampleMinutes: number; writeMinutes: number
  }
  language: string
  effectiveLanguage: string
  showDefaultApp: boolean
  showExplorerCommands: boolean
  explorerCommands: ExplorerCommands | null
  showMenuIcons: boolean
  searchDirectorySizes: boolean
  skipExitIndexSave: boolean
  indexRestartRequired: boolean
  searchServiceAvailable: boolean
  enabled: boolean
  port: number
  address: string | null
  portOverridden: boolean
  running: boolean
  busy: boolean
  error: string | null
}

export type SettingsChange = Partial<IndexSettings & SpaceVolumeSettings & Pick<SettingsStatus,
  'enabled' | 'port' | 'language' | 'searchDirectorySizes' | 'skipExitIndexSave' | 'showDefaultApp'
  | 'showExplorerCommands' | 'showMenuIcons' | 'explorerCommands'>> & { growth?: Partial<SettingsStatus['growth']> }
export type SettingsRequest = { type: 'restartSearchService' } | ({ type: 'applySettings' } & SettingsChange)

export type DesktopMessage =
  | SearchResult
  | IndexStatus
  | SpaceAnalysisResult
  | SpaceHistoryResult
  | { type: 'spaceCapacities'; requestId: number; capacities: Record<string, SpaceVolumeCapacity> }
  | SettingsStatus
  | { type: 'directorySizes'; requestId: number; rows: Pick<SearchRow, 'key' | 'sizeText' | 'sizeBytesText' | 'sizeHint'>[] }
  | { type: 'spacePathError'; requestId: number; message: string }
  | { type: 'fileTypeIcons'; icons: Record<string, string | null> }
  | { type: 'searchExtensions'; requestId: number; extensions?: string[]; error?: string }
  | { type: 'saving'; written: number; total: number; phase?: 'writing' | 'skipping' | 'committing' }
  | { type: 'exitSavePreference'; skipExitIndexSave: boolean; error: string | null }
  | { type: 'quit-complete'; error?: string }
  | { type: 'error'; scope: 'fatal' | 'query' | 'refresh' | 'action'; message: string; requestId?: number }
  | { type: 'notice'; message: string }

export type DesktopRequest =
  | (SettingsRequest & { growth?: SettingsStatus['growth'] })
  | ({ type: 'query'; requestId: number; text: string; sort: SortField; descending: boolean; matchPath: boolean
    offset: number; includeFiles: boolean; includeDirectories: boolean } & AdvancedSearchCriteria)
  | { type: 'searchExtensions' | 'cancelSearchExtensions'; requestId: number }
  | { type: 'spaceAnalysis'; requestId: number; root: string; directoryId: string }
  | { type: 'spaceHistory'; requestId: number; root: string; path: string; fromMs: number; toMs: number }
  | { type: 'spaceCapacities'; requestId: number }
  | { type: 'spacePath'; requestId: number; path: string; root: string; breadcrumbIds: string[]; volumeKey: string | null }
  | { type: 'spaceDetails'; requestId: number; detailId: number; directoryIds: string[]; manualDirectoryIds: string[]; branchIds: string[] }
  | { type: 'spaceExclude'; requestId: number; volumeKey: string; key: string; fileReference: string | null }
  | { type: 'spaceRestore'; requestId: number; volumeKey?: string; key?: string }
  | { type: 'spaceVisibility'; enabled: boolean }
  | { type: 'closeSpaceAnalysis'; requestId: number }
  | { type: 'getStatus' | 'rescan' | 'cancel' | 'skipExitSave' }
  | { type: 'setSkipExitIndexSave'; skipExitIndexSave: boolean }
  | { type: 'fileTypeIcons'; extensions: string[] }
  | { type: FileAction; key: string }

export function listenToBackend(callback: (message: DesktopMessage) => void) {
  return listen<DesktopMessage>('backend-message', event => callback(event.payload))
}

export function listenToOpenSettings(callback: () => void) {
  return listen('open-settings', callback)
}

export function listenToSearchActivation(callback: () => void) {
  return listen('activate-search', callback)
}

export function dragFiles(keys: string[]) {
  return invoke('drag_files', { keys })
}

export function deleteFiles(keys: string[], permanent: boolean) {
  return invoke<boolean>('delete_files', { keys, permanent })
}

export function copyFiles(keys: string[], cut: boolean) {
  return invoke('copy_files', { keys, cut })
}

export function renameFile(key: string, name: string) {
  return invoke<boolean>('rename_file', { key, name })
}

export function startBackend() {
  return invoke('start_backend')
}

export function sendRequest(request: DesktopRequest) {
  return invoke('send_request', { request })
}
