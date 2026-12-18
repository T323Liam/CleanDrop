import { AnimatePresence, motion } from 'framer-motion';
import { CheckCircle2, Loader2, RotateCcw, Sparkles, AlertTriangle, X } from 'lucide-react';
import type { UninstallProgressEvent } from '../types';
import { formatBytes } from '../bridge';

interface StatusPillProps {
  event: UninstallProgressEvent | null;
  restoringId?: string | null;
  onUndo: (snapshotId: string) => void;
  onDismiss: () => void;
}

export function StatusPill({ event, restoringId, onUndo, onDismiss }: StatusPillProps) {
  return (
    <AnimatePresence>
      {event && (
        <motion.div
          key={`${event.appId}-${event.stage}`}
          initial={{ opacity: 0, y: 24, scale: 0.94 }}
          animate={{ opacity: 1, y: 0, scale: 1 }}
          exit={{ opacity: 0, y: 18, scale: 0.95 }}
          transition={{ type: 'spring', stiffness: 420, damping: 32 }}
          className="fixed bottom-5 left-1/2 -translate-x-1/2 z-40 max-w-lg w-[calc(100%-2rem)]"
        >
          <div className="relative overflow-hidden rounded-2xl border border-black/10 dark:border-white/15 bg-white/88 dark:bg-zinc-900/88 backdrop-blur-2xl shadow-[0_12px_40px_rgba(0,0,0,0.16)] px-4 py-3 flex items-center gap-3">
            {/* Subtle progress bar */}
            {event.progress > 0 && event.stage !== 'completed' && event.stage !== 'failed' && (
              <motion.div
                className="absolute bottom-0 left-0 h-[2.5px] bg-sky-500"
                initial={{ width: '0%' }}
                animate={{ width: `${event.progress}%` }}
                transition={{ ease: 'easeOut', duration: 0.35 }}
              />
            )}

            <div className="shrink-0">
              {event.stage === 'completed' ? (
                <div className="w-8 h-8 rounded-xl bg-emerald-500/15 text-emerald-600 dark:text-emerald-400 flex items-center justify-center">
                  <CheckCircle2 className="w-4.5 h-4.5" />
                </div>
              ) : event.stage === 'needs_manual' || event.stage === 'failed' ? (
                <div className="w-8 h-8 rounded-xl bg-amber-500/15 text-amber-600 dark:text-amber-400 flex items-center justify-center">
                  <AlertTriangle className="w-4.5 h-4.5" />
                </div>
              ) : (
                <div className="w-8 h-8 rounded-xl bg-sky-500/15 text-sky-600 dark:text-sky-400 flex items-center justify-center">
                  <Loader2 className="w-4.5 h-4.5 animate-spin" />
                </div>
              )}
            </div>

            <div className="min-w-0 flex-1">
              <div className="flex items-center gap-2">
                <span className="text-[13px] font-semibold truncate text-[var(--text-primary)]">
                  {event.appName}
                </span>
                {event.stage === 'completed' && event.freedBytes > 0 && (
                  <span className="inline-flex items-center gap-1 text-[11px] font-medium px-2 py-0.5 rounded-full bg-emerald-500/12 text-emerald-700 dark:text-emerald-300 shrink-0">
                    <Sparkles className="w-3 h-3" />
                    释放 {formatBytes(event.freedBytes)}
                  </span>
                )}
              </div>
              <p className="text-[12px] text-[var(--text-secondary)] truncate mt-0.5">
                {event.stage === 'completed' && event.snapshotId
                  ? `已静默卸载并清理 ${event.leftoverCount} 项残留（已移入回收站与快照）`
                  : event.message}
              </p>
            </div>

            {event.stage === 'completed' && event.snapshotId && (
              <button
                disabled={restoringId === event.snapshotId}
                onClick={() => onUndo(event.snapshotId!)}
                className="shrink-0 inline-flex items-center gap-1.5 px-3 py-1.5 rounded-xl text-[12px] font-medium bg-black/5 hover:bg-black/10 dark:bg-white/10 dark:hover:bg-white/16 text-[var(--text-primary)] transition-colors cursor-pointer disabled:opacity-50"
              >
                <RotateCcw className={`w-3.5 h-3.5 ${restoringId === event.snapshotId ? 'animate-spin' : ''}`} />
                {restoringId === event.snapshotId ? '还原中...' : '撤销残留'}
              </button>
            )}

            {(event.stage === 'completed' || event.stage === 'failed' || event.stage === 'needs_manual') && (
              <button
                onClick={onDismiss}
                className="shrink-0 p-1 rounded-lg text-[var(--text-muted)] hover:text-[var(--text-primary)] hover:bg-black/5 dark:hover:bg-white/10 transition-colors cursor-pointer"
                aria-label="关闭提示"
              >
                <X className="w-4 h-4" />
              </button>
            )}
          </div>
        </motion.div>
      )}
    </AnimatePresence>
  );
}
