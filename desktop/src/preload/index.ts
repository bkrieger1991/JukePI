import { contextBridge, ipcRenderer } from 'electron'
import type {
  ImportProgressUpdate,
  JoniBoxIpcApi,
  NormalizationProgress
} from '../shared/types'

const api: JoniBoxIpcApi = {
  transport: {
    configure: (params) => ipcRenderer.invoke('transport:configure', params),
    checkConnection: () => ipcRenderer.invoke('transport:checkConnection'),
    getStatus: () => ipcRenderer.invoke('transport:getStatus'),
    getSettings: () => ipcRenderer.invoke('transport:getSettings'),
    updateSettings: (payload) => ipcRenderer.invoke('transport:updateSettings', payload),
    getLastUnknownTag: () => ipcRenderer.invoke('transport:getLastUnknownTag'),
    getLibrary: () => ipcRenderer.invoke('transport:getLibrary'),
    getAlbumCoverDataUrl: (albumId) => ipcRenderer.invoke('transport:getAlbumCoverDataUrl', albumId),
    updateAlbum: (albumId, changes) => ipcRenderer.invoke('transport:updateAlbum', albumId, changes),
    uploadAlbumCover: (albumId, dataUrl) =>
      ipcRenderer.invoke('transport:uploadAlbumCover', albumId, dataUrl),
    deleteAlbum: (albumId) => ipcRenderer.invoke('transport:deleteAlbum', albumId),
    rescanLibrary: () => ipcRenderer.invoke('transport:rescanLibrary'),
    resetAlbumProgress: (albumId) => ipcRenderer.invoke('transport:resetAlbumProgress', albumId),
    resetAlbumStatistics: (albumId) => ipcRenderer.invoke('transport:resetAlbumStatistics', albumId),
    getAlbumStatistics: (albumId) => ipcRenderer.invoke('transport:getAlbumStatistics', albumId),
    getStatistics: () => ipcRenderer.invoke('transport:getStatistics'),
    getAnnouncementPresets: () => ipcRenderer.invoke('transport:getAnnouncementPresets'),
    sendTtsAnnouncement: (params) => ipcRenderer.invoke('transport:sendTtsAnnouncement', params),
    dismissAnnouncement: () => ipcRenderer.invoke('transport:dismissAnnouncement'),
    getAlarms: () => ipcRenderer.invoke('transport:getAlarms'),
    getAlarmSounds: () => ipcRenderer.invoke('transport:getAlarmSounds'),
    createAlarm: (alarmData) => ipcRenderer.invoke('transport:createAlarm', alarmData),
    updateAlarm: (alarmId, alarmData) =>
      ipcRenderer.invoke('transport:updateAlarm', alarmId, alarmData),
    deleteAlarm: (alarmId) => ipcRenderer.invoke('transport:deleteAlarm', alarmId),
    toggleAlarm: (alarmId, enabled) => ipcRenderer.invoke('transport:toggleAlarm', alarmId, enabled),
    testAlarm: (alarmId) => ipcRenderer.invoke('transport:testAlarm', alarmId),
    snoozeAlarm: () => ipcRenderer.invoke('transport:snoozeAlarm'),
    dismissAlarm: () => ipcRenderer.invoke('transport:dismissAlarm'),
    rebootDevice: () => ipcRenderer.invoke('transport:rebootDevice'),
    restartPlayer: () => ipcRenderer.invoke('transport:restartPlayer'),
    shutdownDevice: () => ipcRenderer.invoke('transport:shutdownDevice'),
    getWebappUrls: () => ipcRenderer.invoke('transport:getWebappUrls'),
    saveBackupSnapshot: (backupDir, keepLast) =>
      ipcRenderer.invoke('transport:saveBackupSnapshot', backupDir, keepLast),
    previewBackupRestore: (zipPath) => ipcRenderer.invoke('transport:previewBackupRestore', zipPath),
    applyBackupRestore: (zipPath, options) =>
      ipcRenderer.invoke('transport:applyBackupRestore', zipPath, options)
  },
  discovery: {
    discover: (params) => ipcRenderer.invoke('discovery:discover', params)
  },
  media: {
    searchMusic: (query, searchType, limit) =>
      ipcRenderer.invoke('media:searchMusic', query, searchType, limit),
    getArtistAlbums: (artistId, includeSingles) =>
      ipcRenderer.invoke('media:getArtistAlbums', artistId, includeSingles),
    searchAudiobooks: (query, sourceFilter, limit) =>
      ipcRenderer.invoke('media:searchAudiobooks', query, sourceFilter, limit),
    getCuratedSection: (section) => ipcRenderer.invoke('media:getCuratedSection', section),
    getAlbumDetail: (providerId, itemId, extra) =>
      ipcRenderer.invoke('media:getAlbumDetail', providerId, itemId, extra),
    loadFromLink: (url) => ipcRenderer.invoke('media:loadFromLink', url),
    loadLocalFolder: (folderPath) => ipcRenderer.invoke('media:loadLocalFolder', folderPath),
    lookupCoverOnline: (title, artist) =>
      ipcRenderer.invoke('media:lookupCoverOnline', title, artist),
    deployAlbum: (req) => ipcRenderer.invoke('media:deployAlbum', req),
    prepareAlbum: (req) => ipcRenderer.invoke('media:prepareAlbum', req),
    deployRadioTile: (req) => ipcRenderer.invoke('media:deployRadioTile', req),
    prepareRadioTile: (req) => ipcRenderer.invoke('media:prepareRadioTile', req),
    listPreparedAlbums: () => ipcRenderer.invoke('media:listPreparedAlbums'),
    loadPreparedAlbumAsDetail: (folderName) =>
      ipcRenderer.invoke('media:loadPreparedAlbumAsDetail', folderName),
    deployPreparedAlbum: (folderName, transferMode, smbShareRoot) =>
      ipcRenderer.invoke('media:deployPreparedAlbum', folderName, transferMode, smbShareRoot),
    deployAllPrepared: (transferMode, smbShareRoot) =>
      ipcRenderer.invoke('media:deployAllPrepared', transferMode, smbShareRoot),
    deletePreparedAlbum: (folderName) => ipcRenderer.invoke('media:deletePreparedAlbum', folderName),
    cancelImport: () => ipcRenderer.invoke('media:cancelImport'),
    searchRadioBrowser: (query, countryCode, limit) =>
      ipcRenderer.invoke('media:searchRadioBrowser', query, countryCode, limit),
    testRadioStream: (url) => ipcRenderer.invoke('media:testRadioStream', url),
    normalizeLibraryOverSmb: (smbShareRoot) =>
      ipcRenderer.invoke('media:normalizeLibraryOverSmb', smbShareRoot)
  },
  system: {
    pickFolder: (title) => ipcRenderer.invoke('system:pickFolder', title),
    pickImageDataUrl: () => ipcRenderer.invoke('system:pickImageDataUrl'),
    pickZipFile: () => ipcRenderer.invoke('system:pickZipFile'),
    openExternal: (url) => ipcRenderer.invoke('system:openExternal', url),
    getDefaultPaths: () => ipcRenderer.invoke('system:getDefaultPaths')
  },
  events: {
    onImportProgress: (cb) => {
      const listener = (_event: Electron.IpcRendererEvent, update: ImportProgressUpdate): void =>
        cb(update)
      ipcRenderer.on('media:importProgress', listener)
      return () => ipcRenderer.removeListener('media:importProgress', listener)
    },
    onNormalizationProgress: (cb) => {
      const listener = (_event: Electron.IpcRendererEvent, progress: NormalizationProgress): void =>
        cb(progress)
      ipcRenderer.on('media:normalizationProgress', listener)
      return () => ipcRenderer.removeListener('media:normalizationProgress', listener)
    }
  }
}

contextBridge.exposeInMainWorld('jonibox', api)
