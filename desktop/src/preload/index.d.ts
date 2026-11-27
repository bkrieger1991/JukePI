import type { JoniBoxIpcApi } from '../shared/types'

declare global {
  interface Window {
    jonibox: JoniBoxIpcApi
  }
}

export {}
