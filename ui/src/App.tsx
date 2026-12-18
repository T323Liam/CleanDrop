import { useEffect, useMemo, useRef, useState } from 'react';
import { AnimatePresence, motion } from 'framer-motion';
import {
  ArrowUpDown,
  Check,
  ChevronDown,
  History,
  Layers,
  Minus,
  Moon,
  RefreshCw,
  Search,
  Sparkles,
  Square,
  Sun,
  X
} from 'lucide-react';
import { bridge, formatBytes } from './bridge';
import type { CleanupSnapshot, InstalledApp, UninstallProgressEvent } from './types';
import { AnimatedBytes } from './components/AnimatedNumber';
import { AppRow } from './components/AppRow';
import { StatusPill } from './components/StatusPill';
import { SnapshotDrawer } from './components/SnapshotDrawer';

type FilterMode = 'all' | 'desktop' | 'store';
type SortMode = 'size' | 'name' | 'date';

const SORT_OPTIONS: { value: SortMode; label: string }[] = [
  { value: 'size', label: '体积最大' },
  { value: 'name', label: '按名称' },
  { value: 'date', label: '最近安装' }
];

function getInitialDarkMode(): boolean {
  try {
    const saved = window.localStorage.getItem('cleandrop-theme');
    if (saved === 'dark') return true;
    if (saved === 'light') return false;
  } catch {
    // Ignore storage errors
  }
  return Boolean(window.matchMedia?.('(prefers-color-scheme: dark)').matches);
}

export function App() {
  const [apps, setApps] = useState<InstalledApp[]>([]);
  const [loading, setLoading] = useState(true);
  const [search, setSearch] = useState('');
  const [filter, setFilter] = useState<FilterMode>('all');
  const [sortBy, setSortBy] = useState<SortMode>('size');
  const [isDark, setIsDark] = useState<boolean>(getInitialDarkMode);
  const [isMaximized, setIsMaximized] = useState(false);

  const [progressMap, setProgressMap] = useState<Record<string, UninstallProgressEvent>>({});
  const [activePill, setActivePill] = useState<UninstallProgressEvent | null>(null);

  const [snapshots, setSnapshots] = useState<CleanupSnapshot[]>([]);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [restoringId, setRestoringId] = useState<string | null>(null);
  const [clearingSnapshots, setClearingSnapshots] = useState(false);
  const [sortMenuOpen, setSortMenuOpen] = useState(false);

  const searchInputRef = useRef<HTMLInputElement>(null);
  const sortMenuRef = useRef<HTMLDivElement>(null);
  const dismissTimerRef = useRef<number | null>(null);
  const initialReadySentRef = useRef(false);

  // Close sort dropdown on click outside
  useEffect(() => {
    if (!sortMenuOpen) return;
    const onPointerDown = (e: MouseEvent) => {
      if (sortMenuRef.current && !sortMenuRef.current.contains(e.target as Node)) {
        setSortMenuOpen(false);
      }
    };
    window.addEventListener('mousedown', onPointerDown);
    return () => window.removeEventListener('mousedown', onPointerDown);
  }, [sortMenuOpen]);

  // Sync dark class & Win11 Mica theme
  useEffect(() => {
    document.documentElement.classList.toggle('dark', isDark);
    bridge.setTheme(isDark);
  }, [isDark]);

  const toggleTheme = () => {
    setIsDark((prev) => {
      const next = !prev;
      try {
        window.localStorage.setItem('cleandrop-theme', next ? 'dark' : 'light');
      } catch {
        // Ignore storage errors
      }
      return next;
    });
  };

  // Hide native WPF splash immediately once initial app scan finishes
  useEffect(() => {
    if (!bridge.isNative || loading || initialReadySentRef.current) return;
    initialReadySentRef.current = true;
    bridge.notifyReady();
  }, [loading]);

  // Allow edge/corner resizing only when window is normal; leave right edge free for scrollbar
  useEffect(() => {
    if (!bridge.isNative || isMaximized) {
      document.body.style.cursor = '';
      return;
    }
    const EDGE = 3;
    const getHitTest = (x: number, y: number) => {
      const w = window.innerWidth;
      const h = window.innerHeight;
      const left = x < EDGE;
      const rightCorner = x >= w - EDGE && (y < EDGE || y >= h - EDGE);
      const top = y < EDGE;
      const bottom = y >= h - EDGE;

      if (top && left) return { ht: 13, cursor: 'nwse-resize' };
      if (top && rightCorner) return { ht: 14, cursor: 'nesw-resize' };
      if (bottom && left) return { ht: 16, cursor: 'nesw-resize' };
      if (bottom && rightCorner) return { ht: 17, cursor: 'nwse-resize' };
      if (left) return { ht: 10, cursor: 'ew-resize' };
      if (top) return { ht: 12, cursor: 'ns-resize' };
      if (bottom) return { ht: 15, cursor: 'ns-resize' };
      return null;
    };

    const onMouseMove = (e: MouseEvent) => {
      const hit = getHitTest(e.clientX, e.clientY);
      document.body.style.cursor = hit ? hit.cursor : '';
    };

    const onMouseDown = (e: MouseEvent) => {
      if (e.button !== 0) return;
      const hit = getHitTest(e.clientX, e.clientY);
      if (hit) {
        e.preventDefault();
        bridge.startResize(hit.ht);
      }
    };

    window.addEventListener('mousemove', onMouseMove);
    window.addEventListener('mousedown', onMouseDown, true);
    return () => {
      document.body.style.cursor = '';
      window.removeEventListener('mousemove', onMouseMove);
      window.removeEventListener('mousedown', onMouseDown, true);
    };
  }, [isMaximized]);

  // Keyboard shortcut Ctrl+K / /
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if ((e.ctrlKey && e.key.toLowerCase() === 'k') || (e.key === '/' && document.activeElement !== searchInputRef.current)) {
        e.preventDefault();
        searchInputRef.current?.focus();
      } else if (e.key === 'Escape') {
        if (sortMenuOpen) setSortMenuOpen(false);
        else if (drawerOpen) setDrawerOpen(false);
        else if (search) setSearch('');
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [drawerOpen, search, sortMenuOpen]);

  const loadAll = async () => {
    setLoading(true);
    try {
      if (bridge.isNative) {
        const [scanned, snaps] = await Promise.all([bridge.scanApps(), bridge.listSnapshots()]);
        setApps(scanned);
        setSnapshots(snaps);
      } else {
        setApps([]);
      }
    } catch {
      // Ignore scan errors
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    loadAll();

    const unsubAppend = bridge.onAppsAppend((incoming) => {
      setApps((prev) => {
        const existingIds = new Set(prev.map((a) => a.id));
        const fresh = incoming.filter((a) => !existingIds.has(a.id));
        return fresh.length > 0 ? [...prev, ...fresh] : prev;
      });
    });

    const unsubPatch = bridge.onAppsPatch((patches) => {
      if (patches.length === 0) return;
      const byId = new Map(patches.map((p) => [p.id, p]));
      setApps((prev) => {
        let changed = false;
        const next = prev.map((app) => {
          const patch = byId.get(app.id);
          if (!patch) return app;
          const nextIcon = patch.iconDataUrl ?? app.iconDataUrl;
          const nextSize = typeof patch.sizeBytes === 'number' && patch.sizeBytes > 0 ? patch.sizeBytes : app.sizeBytes;
          if (nextIcon === app.iconDataUrl && nextSize === app.sizeBytes) return app;
          changed = true;
          return { ...app, iconDataUrl: nextIcon, sizeBytes: nextSize };
        });
        return changed ? next : prev;
      });
    });

    const unsubWindowState = bridge.onWindowState((s) => {
      setIsMaximized(s.maximized);
    });

    const unsub = bridge.onUninstallProgress((evt) => {
      setProgressMap((prev) => ({ ...prev, [evt.appId]: evt }));
      setActivePill(evt);

      if (dismissTimerRef.current) {
        window.clearTimeout(dismissTimerRef.current);
        dismissTimerRef.current = null;
      }

      if (evt.stage === 'completed') {
        setApps((prev) => prev.filter((a) => a.id !== evt.appId));
        bridge.listSnapshots().then(setSnapshots).catch(() => {});

        dismissTimerRef.current = window.setTimeout(() => {
          setActivePill((curr) => (curr?.appId === evt.appId && curr?.stage === 'completed' ? null : curr));
        }, 7000);
      }
    });

    return () => {
      unsub();
      unsubAppend();
      unsubPatch();
      unsubWindowState();
      if (dismissTimerRef.current) window.clearTimeout(dismissTimerRef.current);
    };
  }, []);

  const handleUninstall = async (app: InstalledApp, opts?: { forceClean?: boolean; interactive?: boolean }) => {
    setProgressMap((prev) => ({
      ...prev,
      [app.id]: {
        type: 'uninstall.progress',
        appId: app.id,
        appName: app.name,
        stage: 'queued',
        progress: 6,
        message: '准备卸载...',
        freedBytes: 0,
        leftoverCount: 0
      }
    }));

    try {
      await bridge.uninstallApp(app.id, opts);
    } catch (err: any) {
      setProgressMap((prev) => ({
        ...prev,
        [app.id]: {
          type: 'uninstall.progress',
          appId: app.id,
          appName: app.name,
          stage: 'failed',
          progress: 0,
          message: err?.message ?? '启动卸载失败',
          freedBytes: 0,
          leftoverCount: 0
        }
      }));
    }
  };

  const handleRestoreSnapshot = async (snapshotId: string) => {
    if (restoringId) return;
    setRestoringId(snapshotId);
    try {
      const res = await bridge.restoreSnapshot(snapshotId);
      const updated = await bridge.listSnapshots();
      setSnapshots(updated);
      if (dismissTimerRef.current) {
        window.clearTimeout(dismissTimerRef.current);
        dismissTimerRef.current = null;
      }
      setActivePill({
        type: 'uninstall.progress',
        appId: snapshotId,
        appName: res.snapshot?.appName ?? '恢复记录',
        stage: res.ok ? 'completed' : 'failed',
        progress: res.ok ? 100 : 0,
        message: res.message,
        freedBytes: 0,
        leftoverCount: 0
      });
      dismissTimerRef.current = window.setTimeout(() => {
        setActivePill((curr) => (curr?.appId === snapshotId ? null : curr));
      }, 5000);
    } catch (err: any) {
      if (dismissTimerRef.current) {
        window.clearTimeout(dismissTimerRef.current);
        dismissTimerRef.current = null;
      }
      setActivePill({
        type: 'uninstall.progress',
        appId: snapshotId,
        appName: '恢复失败',
        stage: 'failed',
        progress: 0,
        message: err?.message ?? '无法恢复该记录',
        freedBytes: 0,
        leftoverCount: 0
      });
    } finally {
      setRestoringId(null);
    }
  };

  const handleClearSnapshots = async () => {
    if (clearingSnapshots || snapshots.length === 0) return;
    setClearingSnapshots(true);
    try {
      const res = await bridge.clearSnapshots();
      setSnapshots([]);
      setActivePill({
        type: 'uninstall.progress',
        appId: 'snapshots-cleared',
        appName: '清理记录',
        stage: 'completed',
        progress: 100,
        message: `已清空 ${res.clearedCount} 条记录`,
        freedBytes: 0,
        leftoverCount: 0
      });
      if (dismissTimerRef.current) window.clearTimeout(dismissTimerRef.current);
      dismissTimerRef.current = window.setTimeout(() => {
        setActivePill((curr) => (curr?.appId === 'snapshots-cleared' ? null : curr));
      }, 3500);
    } finally {
      setClearingSnapshots(false);
    }
  };

  const filteredApps = useMemo(() => {
    const q = search.trim().toLowerCase();
    return apps
      .filter((app) => {
        if (filter === 'desktop' && app.source !== 'Desktop') return false;
        if (filter === 'store' && app.source !== 'Store') return false;
        if (!q) return true;
        return (
          app.name.toLowerCase().includes(q) ||
          app.publisher.toLowerCase().includes(q) ||
          app.installLocation.toLowerCase().includes(q)
        );
      })
      .sort((a, b) => {
        if (sortBy === 'size') return b.sizeBytes - a.sizeBytes;
        if (sortBy === 'name') return a.name.localeCompare(b.name, 'zh-CN');
        return (b.installDate || '').localeCompare(a.installDate || '');
      });
  }, [apps, filter, search, sortBy]);

  const totalInstalledBytes = useMemo(() => apps.reduce((sum, a) => sum + (a.sizeBytes || 0), 0), [apps]);
  const filteredBytes = useMemo(() => filteredApps.reduce((sum, a) => sum + (a.sizeBytes || 0), 0), [filteredApps]);
  const isFiltered = search.trim().length > 0 || filter !== 'all';
  const displayedFreedBytes = useMemo(
    () => snapshots.filter((s) => !s.restored).reduce((sum, s) => sum + (s.freedBytes || 0), 0),
    [snapshots]
  );

  if (bridge.isNative && loading && !initialReadySentRef.current) {
    return null;
  }

  return (
    <div className={`h-screen w-screen flex flex-col ${bridge.isNative ? 'bg-transparent' : 'bg-[var(--mica-tint)]'} transition-colors duration-300 overflow-hidden`}>
      {/* Custom Win11 Title Bar */}
      <header
        onMouseDown={(e) => {
          if (e.button !== 0) return;
          if ((e.target as HTMLElement).closest('button, input')) return;
          if (e.detail === 2) bridge.maximize();
          else bridge.startDrag();
        }}
        className="h-11 shrink-0 pl-4 pr-2 flex items-center justify-between border-b border-black/5 dark:border-white/6 select-none"
      >
        <div className="flex items-center gap-2.5">
          <div className="w-6 h-6 rounded-lg bg-gradient-to-br from-sky-500 to-blue-600 flex items-center justify-center shadow-xs">
            <Sparkles className="w-3.5 h-3.5 text-white" />
          </div>
          <span className="text-[13px] font-semibold tracking-tight text-[var(--text-primary)]">CleanDrop</span>
        </div>

        <div className="flex items-center gap-1">
          <button
            onClick={() => setDrawerOpen(true)}
            className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-lg text-[12px] font-medium text-[var(--text-secondary)] hover:text-[var(--text-primary)] hover:bg-[var(--surface-subtle)] transition-colors cursor-pointer"
          >
            <History className="w-3.5 h-3.5" />
            <span>清理记录</span>
            {snapshots.filter((s) => !s.restored).length > 0 && (
              <span className="px-1.5 py-0.2 rounded-full text-[10.5px] bg-sky-500/15 text-sky-600 dark:text-sky-300 font-semibold">
                {snapshots.filter((s) => !s.restored).length}
              </span>
            )}
          </button>

          <button
            onClick={loadAll}
            disabled={loading}
            title="刷新列表"
            className="p-1.5 rounded-lg text-[var(--text-secondary)] hover:text-[var(--text-primary)] hover:bg-[var(--surface-subtle)] transition-colors cursor-pointer disabled:opacity-40"
          >
            <RefreshCw className={`w-3.5 h-3.5 ${loading ? 'animate-spin' : ''}`} />
          </button>

          <button
            onClick={toggleTheme}
            title={isDark ? '切换浅色' : '切换深色'}
            className="p-1.5 rounded-lg text-[var(--text-secondary)] hover:text-[var(--text-primary)] hover:bg-[var(--surface-subtle)] transition-colors cursor-pointer mr-1"
          >
            {isDark ? <Sun className="w-3.5 h-3.5" /> : <Moon className="w-3.5 h-3.5" />}
          </button>

          <button
            onClick={() => bridge.minimize()}
            title="最小化"
            className="w-8 h-7 rounded-md flex items-center justify-center text-[var(--text-secondary)] hover:bg-black/6 dark:hover:bg-white/10 transition-colors cursor-pointer"
            aria-label="最小化"
          >
            <Minus className="w-3.5 h-3.5" />
          </button>
          <button
            onClick={() => bridge.maximize()}
            title={isMaximized ? '向下还原' : '最大化'}
            className="w-8 h-7 rounded-md flex items-center justify-center text-[var(--text-secondary)] hover:bg-black/6 dark:hover:bg-white/10 transition-colors cursor-pointer"
            aria-label={isMaximized ? '向下还原' : '最大化'}
          >
            {isMaximized ? (
              <svg className="w-3 h-3" viewBox="0 0 12 12" fill="none" stroke="currentColor" strokeWidth="1.2">
                <rect x="1.5" y="3.5" width="7" height="7" rx="1" />
                <path d="M3.5 3.5V2.5a1 1 0 0 1 1-1h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1h-1" />
              </svg>
            ) : (
              <Square className="w-3 h-3" />
            )}
          </button>
          <button
            onClick={() => bridge.close()}
            title="关闭"
            className="w-8 h-7 rounded-md flex items-center justify-center text-[var(--text-secondary)] hover:bg-rose-500 hover:text-white transition-colors cursor-pointer"
            aria-label="关闭"
          >
            <X className="w-3.5 h-3.5" />
          </button>
        </div>
      </header>

      {/* Top Overview & Controls */}
      <div className="px-5 pt-4 pb-3 shrink-0 space-y-3.5 max-w-5xl w-full mx-auto">
        <div className="flex flex-wrap items-end justify-between gap-4">
          <div>
            <h1 className="text-[20px] font-semibold tracking-tight text-[var(--text-primary)]">
              已安装应用
            </h1>
            <p className="text-[12px] text-[var(--text-secondary)] mt-0.5 tabular-nums">
              {isFiltered ? (
                <>
                  显示 {filteredApps.length} / {apps.length} 个应用
                  {filteredBytes > 0 ? ` · ${formatBytes(filteredBytes)}` : ''}
                </>
              ) : (
                <>
                  共 {apps.length} 个应用
                  {totalInstalledBytes > 0 ? ` · 共 ${formatBytes(totalInstalledBytes)}` : ''}
                </>
              )}
            </p>
          </div>

          {/* Rolling Freed Space Counter */}
          <div className="px-3.5 py-2 rounded-xl border border-[var(--card-border)] bg-[var(--card-bg)] flex items-center gap-3">
            <div className="w-7 h-7 rounded-lg bg-emerald-500/12 text-emerald-600 dark:text-emerald-400 flex items-center justify-center">
              <Sparkles className="w-3.5 h-3.5" />
            </div>
            <div>
              <div className="text-[10.5px] text-[var(--text-muted)] leading-none">已释放空间</div>
              <AnimatedBytes
                value={displayedFreedBytes}
                className="text-[15px] font-bold text-[var(--text-primary)] tabular-nums leading-tight mt-0.5 block"
              />
            </div>
          </div>
        </div>

        {/* Search + Filter Pills + Sort */}
        <div className="flex flex-wrap items-center gap-2.5">
          <div className="relative flex-1 min-w-[220px]">
            <Search className="w-4 h-4 text-[var(--text-muted)] absolute left-3 top-1/2 -translate-y-1/2 pointer-events-none" />
            <input
              ref={searchInputRef}
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="搜索应用..."
              className="w-full h-9 pl-9 pr-8 rounded-xl border border-[var(--card-border)] focus:border-sky-500/60 bg-[var(--card-bg)] focus:bg-[var(--card-bg-hover)] text-[13px] text-[var(--text-primary)] placeholder:text-[var(--text-muted)] outline-none transition-all"
            />
            {search && (
              <button
                onClick={() => setSearch('')}
                className="absolute right-2.5 top-1/2 -translate-y-1/2 text-[var(--text-muted)] hover:text-[var(--text-primary)] cursor-pointer"
              >
                <X className="w-3.5 h-3.5" />
              </button>
            )}
          </div>

          <div className="flex items-center gap-1 p-1 rounded-xl border border-[var(--card-border)] bg-[var(--card-bg)]">
            {(
              [
                ['all', '全部'],
                ['desktop', '桌面软件'],
                ['store', '商店应用']
              ] as [FilterMode, string][]
            ).map(([key, label]) => (
              <button
                key={key}
                onClick={() => setFilter(key)}
                className={`relative px-2.5 py-1 rounded-lg text-[12px] font-medium transition-colors cursor-pointer ${
                  filter === key
                    ? 'text-[var(--text-primary)]'
                    : 'text-[var(--text-secondary)] hover:text-[var(--text-primary)]'
                }`}
              >
                {filter === key && (
                  <motion.span
                    layoutId="filter-pill"
                    transition={{ type: 'spring', stiffness: 480, damping: 36 }}
                    className="absolute inset-0 rounded-lg bg-black/[0.06] dark:bg-white/[0.12]"
                  />
                )}
                <span className="relative z-10">{label}</span>
              </button>
            ))}
          </div>

          {/* Custom Win11 Sort Dropdown */}
          <div ref={sortMenuRef} className="relative">
            <button
              type="button"
              onClick={() => setSortMenuOpen((v) => !v)}
              className="flex items-center gap-1.5 h-9 px-3 rounded-xl border border-[var(--card-border)] hover:border-[var(--card-border-hover)] bg-[var(--card-bg)] hover:bg-[var(--card-bg-hover)] text-[12px] text-[var(--text-primary)] font-medium transition-colors cursor-pointer select-none"
            >
              <ArrowUpDown className="w-3.5 h-3.5 text-[var(--text-muted)]" />
              <span>{SORT_OPTIONS.find((o) => o.value === sortBy)?.label}</span>
              <ChevronDown
                className={`w-3.5 h-3.5 text-[var(--text-muted)] transition-transform duration-200 ${
                  sortMenuOpen ? 'rotate-180' : ''
                }`}
              />
            </button>

            <AnimatePresence>
              {sortMenuOpen && (
                <motion.div
                  initial={{ opacity: 0, y: -6, scale: 0.97 }}
                  animate={{ opacity: 1, y: 0, scale: 1 }}
                  exit={{ opacity: 0, y: -4, scale: 0.97 }}
                  transition={{ duration: 0.16, ease: [0.22, 1, 0.36, 1] }}
                  className="absolute right-0 mt-1.5 w-40 p-1 rounded-xl border border-black/10 dark:border-white/12 bg-white/95 dark:bg-zinc-900/95 backdrop-blur-2xl shadow-[0_10px_30px_rgba(0,0,0,0.14)] dark:shadow-[0_12px_32px_rgba(0,0,0,0.45)] z-30"
                >
                  {SORT_OPTIONS.map((opt) => {
                    const active = sortBy === opt.value;
                    return (
                      <button
                        key={opt.value}
                        type="button"
                        onClick={() => {
                          setSortBy(opt.value);
                          setSortMenuOpen(false);
                        }}
                        className={`w-full flex items-center justify-between gap-2 px-2.5 py-2 rounded-lg text-[12px] transition-colors cursor-pointer ${
                          active
                            ? 'bg-sky-500/12 text-sky-700 dark:text-sky-300 font-semibold'
                            : 'text-[var(--text-primary)] hover:bg-black/[0.05] dark:hover:bg-white/[0.08]'
                        }`}
                      >
                        <span>{opt.label}</span>
                        {active && <Check className="w-3.5 h-3.5 shrink-0" />}
                      </button>
                    );
                  })}
                </motion.div>
              )}
            </AnimatePresence>
          </div>
        </div>
      </div>

      {/* Scrollable App List */}
      <main className="flex-1 overflow-y-auto px-5 pb-20">
        <div className="max-w-5xl w-full mx-auto">
          {loading ? (
            <div className="space-y-2 pt-1">
              {Array.from({ length: 7 }).map((_, idx) => (
                <div
                  key={idx}
                  className="h-[66px] rounded-xl border border-[var(--card-border)] bg-[var(--card-bg)] px-4 flex items-center gap-3.5 animate-pulse"
                >
                  <div className="w-10 h-10 rounded-xl bg-black/8 dark:bg-white/10" />
                  <div className="flex-1 space-y-2">
                    <div className="h-3.5 w-44 rounded bg-black/8 dark:bg-white/10" />
                    <div className="h-2.5 w-28 rounded bg-black/5 dark:bg-white/6" />
                  </div>
                  <div className="w-16 h-7 rounded-lg bg-black/6 dark:bg-white/8" />
                </div>
              ))}
            </div>
          ) : filteredApps.length === 0 ? (
            <div className="py-24 flex flex-col items-center justify-center text-center">
              <div className="w-12 h-12 rounded-2xl bg-[var(--surface-subtle)] flex items-center justify-center mb-3">
                <Layers className="w-6 h-6 text-[var(--text-muted)]" />
              </div>
              <p className="text-[14px] font-medium text-[var(--text-primary)]">没找到相关应用</p>
              <p className="text-[12px] text-[var(--text-secondary)] mt-1">
                换个关键词试试
              </p>
            </div>
          ) : (
            <AnimatePresence initial={false}>
              {filteredApps.map((app) => (
                <AppRow
                  key={app.id}
                  app={app}
                  progressEvent={progressMap[app.id]}
                  onUninstall={handleUninstall}
                />
              ))}
            </AnimatePresence>
          )}
        </div>
      </main>

      {/* Floating Status Pill */}
      <StatusPill
        event={activePill}
        restoringId={restoringId}
        onUndo={handleRestoreSnapshot}
        onDismiss={() => setActivePill(null)}
      />

      {/* Snapshots & Restore Drawer */}
      <SnapshotDrawer
        open={drawerOpen}
        snapshots={snapshots}
        restoringId={restoringId}
        clearing={clearingSnapshots}
        onClose={() => setDrawerOpen(false)}
        onRestore={handleRestoreSnapshot}
        onClearAll={handleClearSnapshots}
      />
    </div>
  );
}

export default App;
