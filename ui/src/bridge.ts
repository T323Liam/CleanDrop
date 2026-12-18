import type { CleanupSnapshot, InstalledApp, LeftoverItem, UninstallProgressEvent } from './types';

interface PendingRequest {
  resolve: (data: any) => void;
  reject: (err: Error) => void;
  timer: number;
}

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage: (message: unknown) => void;
        addEventListener: (event: string, listener: (e: { data: any }) => void) => void;
      };
    };
  }
}

type ProgressListener = (evt: UninstallProgressEvent) => void;
export interface AppPatchItem {
  id: string;
  iconDataUrl?: string;
  sizeBytes?: number;
}
type AppsAppendListener = (apps: InstalledApp[]) => void;
type AppsPatchListener = (patches: AppPatchItem[]) => void;
type WindowStateListener = (state: { maximized: boolean }) => void;

class NativeBridge {
  private pending = new Map<string, PendingRequest>();
  private progressListeners = new Set<ProgressListener>();
  private appsAppendListeners = new Set<AppsAppendListener>();
  private appsPatchListeners = new Set<AppsPatchListener>();
  private windowStateListeners = new Set<WindowStateListener>();
  private reqCounter = 0;
  private initialized = false;

  constructor() {
    this.init();
  }

  private init() {
    if (this.initialized) return;
    this.initialized = true;

    window.chrome?.webview?.addEventListener('message', (event) => {
      let msg: any;
      try {
        msg = typeof event.data === 'string' ? JSON.parse(event.data) : event.data;
      } catch {
        return;
      }
      if (!msg) return;

      if (msg.type === 'response' && msg.requestId) {
        const req = this.pending.get(msg.requestId);
        if (req) {
          this.pending.delete(msg.requestId);
          window.clearTimeout(req.timer);
          if (msg.ok) req.resolve(msg.data);
          else req.reject(new Error(msg.data?.error ?? msg.data?.message ?? '操作失败'));
        }
        return;
      }

      if (msg.type === 'uninstall.progress') {
        for (const listener of this.progressListeners) {
          listener(msg as UninstallProgressEvent);
        }
        return;
      }

      if (msg.type === 'apps.append' && Array.isArray(msg.apps)) {
        for (const listener of this.appsAppendListeners) {
          listener(msg.apps as InstalledApp[]);
        }
        return;
      }

      if (msg.type === 'apps.patch' && Array.isArray(msg.patches)) {
        for (const listener of this.appsPatchListeners) {
          listener(msg.patches as AppPatchItem[]);
        }
        return;
      }

      if (msg.type === 'window.state') {
        for (const listener of this.windowStateListeners) {
          listener({ maximized: Boolean(msg.maximized) });
        }
      }
    });
  }

  public get isNative(): boolean {
    return Boolean(window.chrome?.webview);
  }

  public onUninstallProgress(listener: ProgressListener): () => void {
    this.progressListeners.add(listener);
    return () => this.progressListeners.delete(listener);
  }

  public onAppsAppend(listener: AppsAppendListener): () => void {
    this.appsAppendListeners.add(listener);
    return () => this.appsAppendListeners.delete(listener);
  }

  public onAppsPatch(listener: AppsPatchListener): () => void {
    this.appsPatchListeners.add(listener);
    return () => this.appsPatchListeners.delete(listener);
  }

  public onWindowState(listener: WindowStateListener): () => void {
    this.windowStateListeners.add(listener);
    return () => this.windowStateListeners.delete(listener);
  }

  private send(action: string, payload?: Record<string, unknown>) {
    if (!window.chrome?.webview) return;
    window.chrome.webview.postMessage({ action, payload });
  }

  private request<T>(action: string, payload?: Record<string, unknown>, timeoutMs = 60000): Promise<T> {
    if (!window.chrome?.webview) {
      return Promise.reject(new Error('WebView2 bridge unavailable'));
    }

    const requestId = `req_${++this.reqCounter}_${Date.now()}`;
    return new Promise<T>((resolve, reject) => {
      const timer = window.setTimeout(() => {
        if (this.pending.delete(requestId)) {
          reject(new Error('请求超时，请稍后重试'));
        }
      }, timeoutMs);
      this.pending.set(requestId, { resolve, reject, timer });
      window.chrome!.webview!.postMessage({ action, requestId, payload });
    });
  }

  public minimize() {
    this.send('window.minimize');
  }

  public maximize() {
    this.send('window.maximize');
  }

  public close() {
    this.send('window.close');
  }

  public startDrag() {
    this.send('window.drag');
  }

  public startResize(hitTest: number) {
    this.send('window.resize', { hitTest });
  }

  public notifyReady() {
    this.send('ui.ready');
  }

  public setTheme(dark: boolean) {
    this.send('theme.set', { dark });
  }

  public openFolder(path: string) {
    this.send('folder.open', { path });
  }

  public async scanApps(): Promise<InstalledApp[]> {
    const res = await this.request<{ apps: InstalledApp[] }>('apps.scan');
    return res.apps;
  }

  public async previewLeftovers(appId: string): Promise<LeftoverItem[]> {
    const res = await this.request<{ items: LeftoverItem[] }>('apps.leftovers', { appId });
    return res.items;
  }

  public async uninstallApp(appId: string, options?: { forceClean?: boolean; interactive?: boolean }): Promise<void> {
    await this.request('apps.uninstall', {
      appId,
      forceClean: Boolean(options?.forceClean),
      interactive: Boolean(options?.interactive)
    });
  }

  public async listSnapshots(): Promise<CleanupSnapshot[]> {
    const res = await this.request<{ snapshots: CleanupSnapshot[] }>('snapshots.list');
    return res.snapshots;
  }

  public async restoreSnapshot(snapshotId: string): Promise<{ ok: boolean; message: string; snapshot?: CleanupSnapshot }> {
    return await this.request('snapshots.restore', { snapshotId }, 180000);
  }

  public async clearSnapshots(): Promise<{ clearedCount: number }> {
    return await this.request('snapshots.clear');
  }
}

export const bridge = new NativeBridge();

export function formatBytes(bytes: number): string {
  if (!bytes || bytes <= 0) return '—';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let idx = 0;
  let val = bytes;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return `${val >= 100 || idx === 0 ? val.toFixed(0) : val.toFixed(1)} ${units[idx]}`;
}
