import { useEffect, useState } from 'react';
import { AnimatePresence, motion } from 'framer-motion';
import { History, RotateCcw, Check, X, FolderArchive, Database, Trash2, ChevronDown } from 'lucide-react';
import type { CleanupSnapshot } from '../types';
import { formatBytes } from '../bridge';

interface SnapshotDrawerProps {
  open: boolean;
  snapshots: CleanupSnapshot[];
  restoringId: string | null;
  clearing: boolean;
  onClose: () => void;
  onRestore: (snapshotId: string) => void;
  onClearAll: () => void;
}

export function SnapshotDrawer({
  open,
  snapshots,
  restoringId,
  clearing,
  onClose,
  onRestore,
  onClearAll
}: SnapshotDrawerProps) {
  const [confirmingClear, setConfirmingClear] = useState(false);
  const [expandedId, setExpandedId] = useState<string | null>(null);

  useEffect(() => {
    if (!confirmingClear) return;
    const timer = window.setTimeout(() => setConfirmingClear(false), 3500);
    return () => window.clearTimeout(timer);
  }, [confirmingClear]);

  useEffect(() => {
    if (!open) {
      setConfirmingClear(false);
      setExpandedId(null);
    }
  }, [open]);

  return (
    <AnimatePresence>
      {open && (
        <>
          <motion.div
            initial={{ opacity: 0 }}
            animate={{ opacity: 1 }}
            exit={{ opacity: 0 }}
            onClick={onClose}
            className="fixed inset-0 z-40 bg-black/20 dark:bg-black/45 backdrop-blur-[2px]"
          />
          <motion.aside
            initial={{ x: '100%' }}
            animate={{ x: 0 }}
            exit={{ x: '100%' }}
            transition={{ type: 'spring', stiffness: 360, damping: 34 }}
            className="fixed top-0 right-0 bottom-0 z-50 w-full max-w-md border-l border-black/10 dark:border-white/12 bg-white/92 dark:bg-zinc-900/92 backdrop-blur-2xl shadow-2xl flex flex-col"
          >
            <div className="px-5 py-4 border-b border-black/8 dark:border-white/10 flex items-center justify-between gap-2">
              <div className="flex items-center gap-2.5 min-w-0">
                <div className="w-8 h-8 rounded-xl bg-sky-500/12 text-sky-600 dark:text-sky-400 flex items-center justify-center shrink-0">
                  <History className="w-4 h-4" />
                </div>
                <div className="min-w-0">
                  <h2 className="text-[14px] font-semibold text-[var(--text-primary)] truncate">清理记录</h2>
                  <p className="text-[11px] text-[var(--text-secondary)] truncate">
                    误删的残留可在这里恢复
                  </p>
                </div>
              </div>
              <div className="flex items-center gap-1.5 shrink-0">
                {snapshots.length > 0 && (
                  <button
                    type="button"
                    disabled={clearing || restoringId !== null}
                    onClick={() => {
                      if (confirmingClear) {
                        setConfirmingClear(false);
                        onClearAll();
                      } else {
                        setConfirmingClear(true);
                      }
                    }}
                    onBlur={() => setConfirmingClear(false)}
                    title="清空全部记录（不影响回收站文件）"
                    className={`inline-flex items-center gap-1 px-2.5 py-1.5 rounded-lg text-[11.5px] font-medium transition-colors cursor-pointer disabled:opacity-50 ${
                      confirmingClear
                        ? 'bg-rose-500 hover:bg-rose-600 text-white'
                        : 'text-rose-600 dark:text-rose-400 bg-rose-500/10 hover:bg-rose-500/18'
                    }`}
                  >
                    <Trash2 className="w-3.5 h-3.5" />
                    <span>{clearing ? '清空中...' : confirmingClear ? '确认清空' : '清空记录'}</span>
                  </button>
                )}
                <button
                  onClick={onClose}
                  title="关闭"
                  className="p-1.5 rounded-lg text-[var(--text-secondary)] hover:bg-black/5 dark:hover:bg-white/10 transition-colors cursor-pointer"
                >
                  <X className="w-4 h-4" />
                </button>
              </div>
            </div>

            <div className="flex-1 overflow-y-auto p-4 space-y-2.5">
              {snapshots.length === 0 ? (
                <div className="h-full flex flex-col items-center justify-center text-center px-6 py-16">
                  <History className="w-10 h-10 text-[var(--text-muted)] mb-3 opacity-50" />
                  <p className="text-[13px] font-medium text-[var(--text-secondary)]">还没有清理记录</p>
                  <p className="text-[12px] text-[var(--text-muted)] mt-1">
                    卸载软件后会自动记录在这里
                  </p>
                </div>
              ) : (
                snapshots.map((snap) => {
                  const hasDetails = snap.recycledPaths.length > 0 || snap.registryKeysRemoved.length > 0;
                  const isExpanded = expandedId === snap.id;
                  return (
                    <div
                      key={snap.id}
                      onClick={() => hasDetails && setExpandedId(isExpanded ? null : snap.id)}
                      className={`rounded-xl border border-[var(--card-border)] bg-[var(--card-bg)] p-3.5 transition-colors ${
                        hasDetails ? 'hover:border-[var(--card-border-hover)] cursor-pointer' : ''
                      }`}
                    >
                      <div className="flex items-start justify-between gap-3">
                        <div className="min-w-0">
                          <div className="text-[13px] font-semibold text-[var(--text-primary)] truncate">
                            {snap.appName}
                          </div>
                          <div className="text-[11px] text-[var(--text-muted)] mt-0.5 tabular-nums">
                            {snap.timestamp}
                            {snap.freedBytes > 0 ? ` · ${formatBytes(snap.freedBytes)}` : ''}
                          </div>
                        </div>

                        {snap.restored ? (
                          <span className="inline-flex items-center gap-1 px-2.5 py-1 rounded-lg text-[11px] font-medium bg-emerald-500/12 text-emerald-600 dark:text-emerald-400 shrink-0">
                            <Check className="w-3 h-3" />
                            已恢复
                          </span>
                        ) : (
                          <button
                            disabled={restoringId === snap.id}
                            onClick={(e) => {
                              e.stopPropagation();
                              onRestore(snap.id);
                            }}
                            className="shrink-0 inline-flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg text-[11.5px] font-medium bg-sky-500/12 hover:bg-sky-500/20 text-sky-700 dark:text-sky-300 transition-colors cursor-pointer disabled:opacity-50"
                          >
                            <RotateCcw className={`w-3 h-3 ${restoringId === snap.id ? 'animate-spin' : ''}`} />
                            {restoringId === snap.id ? '恢复中...' : '恢复'}
                          </button>
                        )}
                      </div>

                      <div className="flex items-center justify-between gap-3 mt-2.5 pt-2 border-t border-black/5 dark:border-white/5 text-[11px] text-[var(--text-secondary)]">
                        <div className="flex items-center gap-3">
                          <span className="inline-flex items-center gap-1">
                            <FolderArchive className="w-3.5 h-3.5 opacity-70" />
                            {snap.recycledPaths.length} 个文件
                          </span>
                          <span className="inline-flex items-center gap-1">
                            <Database className="w-3.5 h-3.5 opacity-70" />
                            {snap.registryKeysRemoved.length} 项注册表
                          </span>
                        </div>
                        {hasDetails && (
                          <button
                            type="button"
                            onClick={(e) => {
                              e.stopPropagation();
                              setExpandedId(isExpanded ? null : snap.id);
                            }}
                            className="inline-flex items-center gap-0.5 text-[var(--text-muted)] hover:text-[var(--text-primary)] transition-colors cursor-pointer"
                          >
                            <span>明细</span>
                            <ChevronDown
                              className={`w-3.5 h-3.5 transition-transform duration-150 ${isExpanded ? 'rotate-180' : ''}`}
                            />
                          </button>
                        )}
                      </div>

                      {isExpanded && hasDetails && (
                        <div
                          onClick={(e) => e.stopPropagation()}
                          className="mt-2 pt-2 border-t border-black/5 dark:border-white/5 max-h-36 overflow-y-auto space-y-1 text-[10.5px] font-mono text-[var(--text-secondary)] cursor-default"
                        >
                          {snap.recycledPaths.map((p, idx) => (
                            <div key={`f-${idx}`} className="truncate select-text cursor-text" title={p}>
                              {p}
                            </div>
                          ))}
                          {snap.registryKeysRemoved.map((r, idx) => (
                            <div key={`r-${idx}`} className="truncate select-text cursor-text text-[var(--text-muted)]" title={r}>
                              {r}
                            </div>
                          ))}
                        </div>
                      )}
                    </div>
                  );
                })
              )}
            </div>
          </motion.aside>
        </>
      )}
    </AnimatePresence>
  );
}
