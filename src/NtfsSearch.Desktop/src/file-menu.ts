import { invoke } from '@tauri-apps/api/core'
import { nextTick, onBeforeUnmount, ref, shallowRef } from 'vue'
import { fileMenuActions, type ExplorerCommands, type SettingsStatus } from './desktop'
import { t } from './localization'

let nextMenu = 0

/** 两个视图共用一次右键的加载与关闭流程。只有原生菜单返回的编号可以提交。 */
export function useFileMenu(reportError: (message: string) => void, remember: (commands: ExplorerCommands) => void) {
  const app = ref('')
  const commands = shallowRef<[number, string, string][]>([])
  const iconColumn = ref(false)
  const appIcon = ref<string | null>(null)
  const commandIcons = shallowRef<Record<number, string>>({})
  let current = 0
  let selection: string[] = []
  let requestedCommands = false

  function label(action: typeof fileMenuActions[number]) {
    return action.type === 'open' && app.value ? t('file.openIn', { app: app.value }) : t(action.label)
  }

  // 常驻命令只依赖右击时的选区，扩展关闭或仍在加载时也能直接使用。
  function showProperties() {
    void invoke('file_properties', { keys: selection }).catch(error => reportError(String(error)))
  }

  function finish(command?: number) {
    if (!current) return
    const id = current
    current = 0
    selection = []
    app.value = ''
    commands.value = []
    iconColumn.value = false
    appIcon.value = null
    commandIcons.value = {}
    if (!requestedCommands) return
    requestedCommands = false
    void invoke('finish_explorer_menu', { id, command }).catch(error => {
      if (command !== undefined) reportError(String(error))
    })
  }

  // 在原有菜单定位后发起两项独立查询。较慢的回复不能改动下一次右击的菜单。
  function load(element: HTMLElement, settings: SettingsStatus | undefined, file: string | undefined, keys: string[]) {
    const id = current = ++nextMenu
    selection = keys
    // 预留固定列，图标晚到或某一项没有图标都不改变文字起点。
    iconColumn.value = Boolean(settings?.showMenuIcons
      && ((file && settings.showDefaultApp) || (settings.showExplorerCommands && keys.length)))
    if (file && settings?.showDefaultApp) {
      void invoke<string | null>('default_app_name', { key: file }).then(async name => {
        if (id !== current || !name) return
        app.value = name
        if (!iconColumn.value) return
        const icon = await invoke<string | null>('default_app_icon', { key: file, app: name })
        if (id === current) appIcon.value = icon
      }).catch(() => {}) // 关联不可用时沿用“打开”。
    }
    if (!settings?.showExplorerCommands || !keys.length) return
    requestedCommands = true
    const known = settings.explorerCommands ?? {}
    const disabled = Object.keys(known).filter(key => !known[key].enabled)
    void invoke<typeof commands.value>('explorer_commands', { id, keys, disabled }).then(async items => {
      if (id !== current || !items.length) return
      // 只在首次发现时写入，避免把菜单查询变成每次右击都要保存的操作。
      const additions: ExplorerCommands = {}
      for (const [, label, key] of items) {
        if (!known[key]) additions[key] = { label, enabled: true }
      }
      if (Object.keys(additions).length) remember(additions)
      const { top, bottom, height } = element.getBoundingClientRect()
      const below = window.innerHeight - bottom
      // 扩展区向上或向下展开，保持常驻命令的纵向位置。
      commands.value = items
      await nextTick()
      if (id !== current) return
      const group = element.querySelector<HTMLElement>('.explorer-commands')
      if (!group) return
      const above = below < top && group.scrollHeight + 6 > below
      element.classList.toggle('extend-up', above)
      element.style.setProperty('--initial-height', height + 'px')
      element.style.setProperty('--extra-height', Math.max(0, (above ? top : below) - 6) + 'px')
      if (!iconColumn.value) return
      const icons = await invoke<[number, string][]>('explorer_menu_icons', { id })
      if (id === current) commandIcons.value = Object.fromEntries(icons)
    }).catch(() => {}) // 第三方扩展失败时保留所有原有操作。
  }

  onBeforeUnmount(() => finish())
  return { label, commands, iconColumn, appIcon, commandIcons, load, finish, showProperties }
}

/** 上下键按可见顺序循环，焦点移动到不可见命令时由滚动区自动跟随。 */
export function moveMenuFocus(event: KeyboardEvent) {
  if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return
  const menu = event.currentTarget as HTMLElement
  const buttons = Array.from(menu.querySelectorAll('button'))
  const index = buttons.findIndex(button => button === document.activeElement)
  if (buttons.length) buttons[(index + buttons.length + (event.key === 'ArrowDown' ? 1 : -1)) % buttons.length].focus()
  event.preventDefault()
}
