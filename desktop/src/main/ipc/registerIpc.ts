import fs from 'fs'
import fsp from 'fs/promises'
import os from 'os'
import path from 'path'
import { BrowserWindow, dialog, ipcMain, shell } from 'electron'
import type {
  BackupRestoreOptions,
  DeployAlbumRequest,
  DeployRadioRequest,
  UpdateAlbumPayload
} from '../../shared/types'
import { JoniBoxDiscovery } from '../services/discovery'
import { DEFAULT_SMB_SHARE_ROOT, normalizeCoverImage } from '../services/media/packager'
import { MediaImportService } from '../services/media/registry'
import { searchRadioBrowser, testRadioStream } from '../services/radioBrowser'
import { LocalNetworkTransport } from '../services/transport'

export function registerAllIpcHandlers(getMainWindow: () => BrowserWindow | null): void {
  const transport = new LocalNetworkTransport()
  const discovery = new JoniBoxDiscovery()
  const mediaService = new MediaImportService(transport)

  const emitImportProgress = (update: unknown): void => {
    getMainWindow()?.webContents.send('media:importProgress', update)
  }
  const emitNormProgress = (progress: unknown): void => {
    getMainWindow()?.webContents.send('media:normalizationProgress', progress)
  }

  // --- Transport ---
  ipcMain.handle('transport:configure', (_e, params) => transport.configure(params))
  ipcMain.handle('transport:checkConnection', () => transport.checkConnection())
  ipcMain.handle('transport:getStatus', () => transport.getStatus())
  ipcMain.handle('transport:getSettings', () => transport.getSettings())
  ipcMain.handle('transport:updateSettings', (_e, payload) => transport.updateSettings(payload))
  ipcMain.handle('transport:getLastUnknownTag', () => transport.getLastUnknownTag())
  ipcMain.handle('transport:getLibrary', () => transport.getLibrary())
  ipcMain.handle('transport:getAlbumCoverDataUrl', (_e, albumId: string) =>
    transport.getAlbumCoverDataUrl(albumId)
  )
  ipcMain.handle('transport:updateAlbum', (_e, albumId: string, changes: UpdateAlbumPayload) =>
    transport.updateAlbum(albumId, changes)
  )
  ipcMain.handle('transport:uploadAlbumCover', async (_e, albumId: string, dataUrl: string) => {
    const idx = dataUrl.indexOf(',')
    const raw = Buffer.from(idx >= 0 ? dataUrl.slice(idx + 1) : dataUrl, 'base64')
    const norm = await normalizeCoverImage(raw).catch(() => raw)
    return transport.uploadAlbumCoverBytes(albumId, norm, 'cover.jpg')
  })
  ipcMain.handle('transport:deleteAlbum', (_e, albumId: string) => transport.deleteAlbum(albumId))
  ipcMain.handle('transport:rescanLibrary', () => transport.rescanLibrary())
  ipcMain.handle('transport:resetAlbumProgress', (_e, albumId: string) =>
    transport.resetAlbumProgress(albumId)
  )
  ipcMain.handle('transport:resetAlbumStatistics', (_e, albumId: string) =>
    transport.resetAlbumStatistics(albumId)
  )
  ipcMain.handle('transport:getAlbumStatistics', (_e, albumId: string) =>
    transport.getAlbumStatistics(albumId)
  )
  ipcMain.handle('transport:getStatistics', () => transport.getStatistics())
  ipcMain.handle('transport:getAnnouncementPresets', () => transport.getAnnouncementPresets())
  ipcMain.handle('transport:sendTtsAnnouncement', (_e, params) =>
    transport.sendTtsAnnouncement(params)
  )
  ipcMain.handle('transport:dismissAnnouncement', () => transport.dismissAnnouncement())
  ipcMain.handle('transport:getAlarms', () => transport.getAlarms())
  ipcMain.handle('transport:getAlarmSounds', () => transport.getAlarmSounds())
  ipcMain.handle('transport:createAlarm', (_e, data) => transport.createAlarm(data))
  ipcMain.handle('transport:updateAlarm', (_e, id: string, data) =>
    transport.updateAlarm(id, data)
  )
  ipcMain.handle('transport:deleteAlarm', (_e, id: string) => transport.deleteAlarm(id))
  ipcMain.handle('transport:toggleAlarm', (_e, id: string, enabled?: boolean) =>
    transport.toggleAlarm(id, enabled)
  )
  ipcMain.handle('transport:testAlarm', (_e, id: string) => transport.testAlarm(id))
  ipcMain.handle('transport:snoozeAlarm', () => transport.snoozeAlarm())
  ipcMain.handle('transport:dismissAlarm', () => transport.dismissAlarm())
  ipcMain.handle('transport:rebootDevice', () => transport.rebootDevice())
  ipcMain.handle('transport:restartPlayer', () => transport.restartPlayer())
  ipcMain.handle('transport:shutdownDevice', () => transport.shutdownDevice())
  ipcMain.handle('transport:getWebappUrls', () => ({
    webappUrl: transport.getWebappUrl(true),
    setupUrl: transport.getSetupUrl()
  }))

  ipcMain.handle(
    'transport:saveBackupSnapshot',
    async (_e, backupDir: string, keepLast = 10) => {
      const targetDir =
        backupDir.trim() || path.join(os.homedir(), 'Documents', 'JoniBox_Backups')
      const { bytes, filename } = await transport.downloadBackupSnapshot(false)
      await fsp.mkdir(targetDir, { recursive: true })
      const targetPath = path.join(targetDir, filename)
      await fsp.writeFile(targetPath, bytes)

      if (keepLast > 0) {
        const files = (await fsp.readdir(targetDir))
          .filter((n) => n.startsWith('jonibox-snapshot-') && n.endsWith('.zip'))
          .map((n) => {
            const p = path.join(targetDir, n)
            return { p, mtime: fs.statSync(p).mtimeMs }
          })
          .sort((a, b) => b.mtime - a.mtime)
        for (const old of files.slice(keepLast)) {
          await fsp.unlink(old.p).catch(() => {})
        }
      }
      return { path: targetPath, filename }
    }
  )

  ipcMain.handle('transport:previewBackupRestore', async (_e, zipPath: string) => {
    const bytes = await fsp.readFile(zipPath)
    const preview = await transport.restoreBackupSnapshot(bytes, {
      restore_config: true,
      restore_alarms: true,
      restore_library_metadata: true,
      restore_statistics: true,
      dry_run: true
    })
    return { preview, filename: path.basename(zipPath), zipPath }
  })

  ipcMain.handle(
    'transport:applyBackupRestore',
    async (_e, zipPath: string, options: BackupRestoreOptions) => {
      const bytes = await fsp.readFile(zipPath)
      return transport.restoreBackupSnapshot(bytes, { ...options, dry_run: false })
    }
  )

  // --- Discovery ---
  ipcMain.handle(
    'discovery:discover',
    async (_e, params: { host?: string; port?: number; apiToken?: string }) => {
      const health = await discovery.discoverJoniBox({
        port: params.port,
        apiToken: params.apiToken,
        extraHosts: params.host ? [params.host] : undefined
      })
      if (health.connected || health.auth_required) {
        transport.configure({
          host: health.host,
          port: health.port,
          apiToken: params.apiToken
        })
      }
      return health
    }
  )

  // --- Media ---
  ipcMain.handle(
    'media:searchMusic',
    (_e, query: string, searchType: 'album' | 'artist' | 'playlist', limit = 20) =>
      mediaService.searchMusic(query, searchType, limit)
  )
  ipcMain.handle('media:getArtistAlbums', (_e, artistId: string, includeSingles = false) =>
    mediaService.getArtistAlbums(artistId, includeSingles)
  )
  ipcMain.handle(
    'media:searchAudiobooks',
    (_e, query: string, sourceFilter = 'all', limit = 15) =>
      mediaService.searchAudiobooks(query, sourceFilter, limit)
  )
  ipcMain.handle('media:getCuratedSection', (_e, section: string) =>
    mediaService.getCuratedSection(section)
  )
  ipcMain.handle('media:getAlbumDetail', (_e, providerId: string, itemId: string) =>
    mediaService.getAlbumDetail(providerId, itemId)
  )
  ipcMain.handle('media:loadFromLink', (_e, url: string) => mediaService.loadFromLink(url))
  ipcMain.handle('media:loadLocalFolder', (_e, folderPath: string) =>
    mediaService.loadLocalFolder(folderPath)
  )
  ipcMain.handle('media:lookupCoverOnline', (_e, title: string, artist: string) =>
    mediaService.lookupCoverOnline(title, artist)
  )
  ipcMain.handle('media:deployAlbum', (_e, req: DeployAlbumRequest) =>
    mediaService.deployAlbum(req, emitImportProgress)
  )
  ipcMain.handle('media:prepareAlbum', (_e, req: DeployAlbumRequest) =>
    mediaService.prepareAlbum(req, emitImportProgress)
  )
  ipcMain.handle('media:deployRadioTile', (_e, req: DeployRadioRequest) =>
    mediaService.deployRadioTile(req, emitImportProgress)
  )
  ipcMain.handle('media:prepareRadioTile', (_e, req: DeployRadioRequest) =>
    mediaService.prepareRadioTile(req, emitImportProgress)
  )
  ipcMain.handle('media:listPreparedAlbums', () => mediaService.listPreparedAlbums())
  ipcMain.handle('media:loadPreparedAlbumAsDetail', (_e, folderName: string) =>
    mediaService.loadPreparedAlbumAsDetail(folderName)
  )
  ipcMain.handle(
    'media:deployPreparedAlbum',
    (_e, folderName: string, transferMode: 'auto' | 'rest' | 'smb', smbShareRoot?: string) =>
      mediaService.deployPreparedAlbum(folderName, transferMode, smbShareRoot, emitImportProgress)
  )
  ipcMain.handle(
    'media:deployAllPrepared',
    (_e, transferMode: 'auto' | 'rest' | 'smb', smbShareRoot?: string) =>
      mediaService.deployAllPrepared(transferMode, smbShareRoot, emitImportProgress)
  )
  ipcMain.handle('media:deletePreparedAlbum', (_e, folderName: string) =>
    mediaService.deletePreparedAlbum(folderName)
  )
  ipcMain.handle('media:cancelImport', () => {
    mediaService.cancelImport()
  })
  ipcMain.handle(
    'media:searchRadioBrowser',
    (_e, query: string, countryCode = 'DE', limit = 15) =>
      searchRadioBrowser(query, countryCode, limit)
  )
  ipcMain.handle('media:testRadioStream', (_e, url: string) => testRadioStream(url))
  ipcMain.handle('media:normalizeLibraryOverSmb', (_e, smbShareRoot?: string) =>
    mediaService.normalizeLibraryOverSmb(smbShareRoot, emitNormProgress)
  )

  // --- System ---
  ipcMain.handle('system:pickFolder', async (_e, title?: string) => {
    const win = getMainWindow()
    const opts: Electron.OpenDialogOptions = {
      title: title || 'Ordner auswählen',
      properties: ['openDirectory']
    }
    const res = win
      ? await dialog.showOpenDialog(win, opts)
      : await dialog.showOpenDialog(opts)
    return res.canceled ? null : (res.filePaths[0] ?? null)
  })

  ipcMain.handle('system:pickImageDataUrl', async () => {
    const win = getMainWindow()
    const opts: Electron.OpenDialogOptions = {
      title: 'Cover-Bild auswählen',
      properties: ['openFile'],
      filters: [{ name: 'Bilder', extensions: ['jpg', 'jpeg', 'png', 'webp', 'bmp'] }]
    }
    const res = win
      ? await dialog.showOpenDialog(win, opts)
      : await dialog.showOpenDialog(opts)
    if (res.canceled || !res.filePaths[0]) return null
    const raw = await fsp.readFile(res.filePaths[0])
    const norm = await normalizeCoverImage(raw).catch(() => raw)
    return `data:image/jpeg;base64,${norm.toString('base64')}`
  })

  ipcMain.handle('system:pickZipFile', async () => {
    const win = getMainWindow()
    const opts: Electron.OpenDialogOptions = {
      title: 'Backup-Snapshot auswählen',
      properties: ['openFile'],
      filters: [{ name: 'ZIP-Archive', extensions: ['zip'] }]
    }
    const res = win
      ? await dialog.showOpenDialog(win, opts)
      : await dialog.showOpenDialog(opts)
    return res.canceled ? null : (res.filePaths[0] ?? null)
  })

  ipcMain.handle('system:openExternal', (_e, url: string) => shell.openExternal(url))
  ipcMain.handle('system:getDefaultPaths', () => ({
    backupDir: path.join(os.homedir(), 'Documents', 'JoniBox_Backups'),
    smbShareRoot: DEFAULT_SMB_SHARE_ROOT
  }))
}
