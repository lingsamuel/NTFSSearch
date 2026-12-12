import { invoke } from '@tauri-apps/api/core'
import { nextTick, onBeforeUnmount, ref, shallowRef } from 'vue'
import { fileMenuActions, type SettingsStatus } from './desktop'
import { t } from './localization'

let nextMenu = 0

/** 两个视图共用一次右键的加载与关闭流程。只有原生菜单返回的编号可以提交。 */
export function useFileMenu(reportError: (message: string) => void) {
  const app = ref('')
  const commands = shallowRef<[number, string][]>([])
  let current = 0
  let requestedCommands = false

  function label(action: typeof fileMenuActions[number]) {
    return action.type === 'open' && app.value ? t('file.openIn', { app: app.value }) : t(action.label)
  }

  function finish(command?: number) {
    const id = current
    current = 0
    app.value = ''
    commands.value = []
    if (!requestedCommands) return
    requestedCommands = false
    void invoke('finish_explorer_menu', { id, command }).catch(error => {
      if (command !== undefined) reportError(String(error))
    })
  }

  // 在原有菜单定位后发起两项独立查询。较慢的回复不能改动下一次右击的菜单。
  function load(element: HTMLElement, settings: SettingsStatus | undefined, file: string | undefined, keys: string[]) {
    const id = current = ++nextMenu
    if (file && settings?.showDefaultApp) {
      void invoke<string | null>('default_app_name', { key: file }).then(name => {
        if (id === current && name) app.value = name
      }).catch(() => {}) // 关联不可用时沿用“打开”。
    }
    if (!settings?.showExplorerCommands || !keys.length) return
    requestedCommands = true
    void invoke<[number, string][]>('explorer_commands', { id, keys }).then(async items => {
      if (id !== current || !items.length) return
      const { top, bottom, height } = element.getBoundingClientRect()
      const below = window.innerHeight - bottom
      // 在同一菜单内向空余较多的一侧扩展，让原有按钮的屏幕坐标保持不变。
      commands.value = items
      await nextTick()
      if (id !== current) return
      const group = element.querySelector<HTMLElement>('.explorer-commands')
      if (!group) return
      const above = below < top && group.scrollHeight + 6 > below
      element.classList.toggle('extend-up', above)
      element.style.setProperty('--initial-height', height + 'px')
      element.style.setProperty('--extra-height', Math.max(0, (above ? top : below) - 6) + 'px')
    }).catch(() => {}) // 第三方扩展失败时保留所有原有操作。
  }

  onBeforeUnmount(() => finish())
  return { label, commands, load, finish }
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
