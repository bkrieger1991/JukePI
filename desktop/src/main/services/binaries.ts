import fs from 'fs'
import path from 'path'
import { execFileSync } from 'child_process'

function isExistingFile(filePath: string): boolean {
  try {
    return fs.statSync(filePath).isFile()
  } catch {
    return false
  }
}

function getBinSearchDirs(): string[] {
  const dirs: string[] = []
  if (process.resourcesPath) {
    dirs.push(path.join(process.resourcesPath, 'bin'))
  }
  // Dev mode: <repo>/desktop/resources/bin
  dirs.push(path.resolve(__dirname, '../../resources/bin'))
  dirs.push(path.resolve(process.cwd(), 'resources/bin'))
  dirs.push(path.resolve(process.cwd(), 'desktop/resources/bin'))
  return dirs
}

function findInWingetFfmpeg(binaryName: string): string | null {
  const localAppData = process.env.LOCALAPPDATA?.trim()
  if (!localAppData) return null
  const packagesDir = path.join(localAppData, 'Microsoft', 'WinGet', 'Packages')
  if (!fs.existsSync(packagesDir)) return null
  try {
    const entries = fs.readdirSync(packagesDir, { withFileTypes: true })
    for (const entry of entries) {
      if (!entry.isDirectory() || !entry.name.startsWith('Gyan.FFmpeg')) continue
      const pkgDir = path.join(packagesDir, entry.name)
      const subdirs = fs.readdirSync(pkgDir, { withFileTypes: true })
      for (const sub of subdirs) {
        if (!sub.isDirectory()) continue
        const candidate = path.join(pkgDir, sub.name, 'bin', binaryName)
        if (isExistingFile(candidate)) return candidate
      }
      const directCandidate = path.join(pkgDir, 'bin', binaryName)
      if (isExistingFile(directCandidate)) return directCandidate
    }
  } catch {
    return null
  }
  return null
}

function findInPath(binaryName: string): string | null {
  try {
    const out = execFileSync('where.exe', [binaryName], {
      encoding: 'utf8',
      windowsHide: true,
      timeout: 3000
    })
    const firstLine = out
      .split(/\r?\n/)
      .map((line) => line.trim())
      .find(Boolean)
    if (firstLine && isExistingFile(firstLine)) {
      return firstLine
    }
  } catch {
    // ignore
  }
  return null
}

export function findBinaryExecutable(baseName: 'ffmpeg' | 'ffprobe' | 'yt-dlp' | 'deno'): string | null {
  const exeName = process.platform === 'win32' ? `${baseName}.exe` : baseName

  for (const dir of getBinSearchDirs()) {
    const candidate = path.join(dir, exeName)
    if (isExistingFile(candidate)) return candidate
  }

  if (baseName === 'ffmpeg' || baseName === 'ffprobe') {
    const wingetHit = findInWingetFfmpeg(exeName)
    if (wingetHit) return wingetHit
  }

  return findInPath(exeName)
}

export function findFfmpegExecutable(): string | null {
  return findBinaryExecutable('ffmpeg')
}

export function findFfprobeExecutable(): string | null {
  const ffmpegPath = findFfmpegExecutable()
  if (ffmpegPath) {
    const sibling = path.join(
      path.dirname(ffmpegPath),
      process.platform === 'win32' ? 'ffprobe.exe' : 'ffprobe'
    )
    if (isExistingFile(sibling)) return sibling
  }
  return findBinaryExecutable('ffprobe')
}

export function findYtdlpExecutable(): string | null {
  return findBinaryExecutable('yt-dlp')
}

export function findDenoExecutable(): string | null {
  return findBinaryExecutable('deno')
}
