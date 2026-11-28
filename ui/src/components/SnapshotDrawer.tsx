import { AnimatePresence, motion } from 'framer-motion';
import { History, RotateCcw, Check, X, FolderArchive, Database, Trash2 } from 'lucide-react';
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
                  <h2 className="text-[14px] font-semibold text-[var(--text-primary)] truncate">清理记录与快照还原</h2>
                  <p className="text-[11px] text-[var(--text-secondary)] truncate">
                    残留文件在回收站，注册表已保存 .reg 备份
                  </p>
                </div>
              </div>
              <div className="flex items-center gap-1.5 shrink-0">
                {snapshots.length > 0 && (
                  <button
                    type="button"
                    disabled={clearing || restoringId !== null}
                    onClick={onClearAll}
                    title="清空全部清理记录与 .reg 快照（不影响回收站文件）"
                    className="inline-flex items-center gap-1 px-2.5 py-1.5 rounded-lg text-[11.5px] font-medium text-rose-600 dark:text-rose-400 bg-rose-500/10 hover:bg-rose-500/18 transition-colors cursor-pointer disabled:opacity-50"
                  >
                    <Trash2 className="w-3.5 h-3.5" />
                    <span>{clearing ? '清空中...' : '一键清除'}</span>
                  </button>
                )}
                <button
                  onClick={onClose}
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
                  <p className="text-[13px] font-medium text-[var(--text-secondary)]">暂无清理记录</p>
                  <p className="text-[12px] text-[var(--text-muted)] mt-1">
                    卸载应用后，被清理的残留文件与注册表快照会自动出现在这里
                  </p>
                </div>
              ) : (
                snapshots.map((snap) => (
                  <div
                    key={snap.id}
                    className="rounded-xl border border-[var(--card-border)] bg-[var(--card-bg)] p-3.5 transition-colors"
                  >
                    <div className="flex items-start justify-between gap-3">
                      <div className="min-w-0">
                        <div className="text-[13px] font-semibold text-[var(--text-primary)] truncate">
                          {snap.appName}
                        </div>
                        <div className="text-[11px] text-[var(--text-muted)] mt-0.5">
                          {snap.timestamp} · 释放 {formatBytes(snap.freedBytes)}
                        </div>
                      </div>

                      {snap.restored ? (
                        <span className="inline-flex items-center gap-1 px-2.5 py-1 rounded-lg text-[11px] font-medium bg-emerald-500/12 text-emerald-600 dark:text-emerald-400 shrink-0">
                          <Check className="w-3 h-3" />
                          已还原
                        </span>
                      ) : (
                        <button
                          disabled={restoringId === snap.id}
                          onClick={() => onRestore(snap.id)}
                          className="shrink-0 inline-flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg text-[11.5px] font-medium bg-sky-500/12 hover:bg-sky-500/20 text-sky-700 dark:text-sky-300 transition-colors cursor-pointer disabled:opacity-50"
                        >
                          <RotateCcw className={`w-3 h-3 ${restoringId === snap.id ? 'animate-spin' : ''}`} />
                          {restoringId === snap.id ? '还原中...' : '一键还原'}
                        </button>
                      )}
                    </div>

                    <div className="flex items-center gap-3 mt-2.5 pt-2 border-t border-black/5 dark:border-white/5 text-[11px] text-[var(--text-secondary)]">
                      <span className="inline-flex items-center gap-1">
                        <FolderArchive className="w-3.5 h-3.5 opacity-70" />
                        {snap.recycledPaths.length} 项文件/目录
                      </span>
                      <span className="inline-flex items-center gap-1">
                        <Database className="w-3.5 h-3.5 opacity-70" />
                        {snap.registryKeysRemoved.length} 项注册表
                      </span>
                    </div>
                  </div>
                ))
              )}
            </div>
          </motion.aside>
        </>
      )}
    </AnimatePresence>
  );
}
