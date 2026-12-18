import { useEffect, useState } from 'react';
import { AnimatePresence, motion } from 'framer-motion';
import { History, X, Trash2 } from 'lucide-react';
import type { CleanupSnapshot } from '../types';
import { formatBytes } from '../bridge';

interface SnapshotDrawerProps {
  open: boolean;
  snapshots: CleanupSnapshot[];
  clearing: boolean;
  onClose: () => void;
  onClearAll: () => void;
}

export function SnapshotDrawer({
  open,
  snapshots,
  clearing,
  onClose,
  onClearAll
}: SnapshotDrawerProps) {
  const [confirmingClear, setConfirmingClear] = useState(false);

  useEffect(() => {
    if (!confirmingClear) return;
    const timer = window.setTimeout(() => setConfirmingClear(false), 3500);
    return () => window.clearTimeout(timer);
  }, [confirmingClear]);

  useEffect(() => {
    if (!open) {
      setConfirmingClear(false);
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
                  <h2 className="text-[14px] font-semibold text-[var(--text-primary)] truncate">卸载记录</h2>
                  {snapshots.length > 0 && (
                    <p className="text-[11px] text-[var(--text-secondary)] truncate tabular-nums">
                      共 {snapshots.length} 条
                    </p>
                  )}
                </div>
              </div>
              <div className="flex items-center gap-1.5 shrink-0">
                {snapshots.length > 0 && (
                  <button
                    type="button"
                    disabled={clearing}
                    onClick={() => {
                      if (confirmingClear) {
                        setConfirmingClear(false);
                        onClearAll();
                      } else {
                        setConfirmingClear(true);
                      }
                    }}
                    onBlur={() => setConfirmingClear(false)}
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

            <div className="flex-1 overflow-y-auto p-4 space-y-2">
              {snapshots.length === 0 ? (
                <div className="h-full flex flex-col items-center justify-center text-center px-6 py-16">
                  <History className="w-10 h-10 text-[var(--text-muted)] mb-3 opacity-50" />
                  <p className="text-[13px] font-medium text-[var(--text-secondary)]">还没有卸载记录</p>
                  <p className="text-[12px] text-[var(--text-muted)] mt-1">
                    卸载过的软件会记录在这里
                  </p>
                </div>
              ) : (
                snapshots.map((snap) => (
                  <div
                    key={snap.id}
                    className="rounded-xl border border-[var(--card-border)] bg-[var(--card-bg)] px-3.5 py-3 flex items-center justify-between gap-3"
                  >
                    <div className="min-w-0">
                      <div className="text-[13px] font-semibold text-[var(--text-primary)] truncate">
                        {snap.appName}
                      </div>
                      <div className="text-[11px] text-[var(--text-muted)] mt-0.5 tabular-nums">
                        {snap.timestamp}
                      </div>
                    </div>

                    {snap.freedBytes > 0 && (
                      <span className="shrink-0 text-[12px] font-medium text-emerald-600 dark:text-emerald-400 tabular-nums">
                        -{formatBytes(snap.freedBytes)}
                      </span>
                    )}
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
