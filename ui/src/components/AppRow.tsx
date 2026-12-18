import { useEffect, useState } from 'react';
import { AnimatePresence, motion } from 'framer-motion';
import {
  ChevronDown,
  FolderOpen,
  Loader2,
  Package,
  Sparkles,
  Trash2,
  Zap,
  ExternalLink
} from 'lucide-react';
import type { InstalledApp, LeftoverItem, UninstallProgressEvent } from '../types';
import { bridge, formatBytes } from '../bridge';

interface AppRowProps {
  app: InstalledApp;
  progressEvent?: UninstallProgressEvent;
  onUninstall: (app: InstalledApp, opts?: { forceClean?: boolean; interactive?: boolean }) => void;
}

const AVATAR_GRADIENTS = [
  'from-sky-500 to-blue-600',
  'from-violet-500 to-purple-600',
  'from-emerald-500 to-teal-600',
  'from-amber-500 to-orange-600',
  'from-rose-500 to-pink-600',
  'from-indigo-500 to-cyan-600'
];

function pickGradient(name: string): string {
  let hash = 0;
  for (let i = 0; i < name.length; i++) {
    hash = (hash * 31 + name.charCodeAt(i)) | 0;
  }
  return AVATAR_GRADIENTS[Math.abs(hash) % AVATAR_GRADIENTS.length];
}

const LEFTOVER_KIND_LABEL: Record<LeftoverItem['kind'], string> = {
  Directory: '目录',
  File: '文件',
  Registry: '注册表'
};

export function AppRow({ app, progressEvent, onUninstall }: AppRowProps) {
  const [expanded, setExpanded] = useState(false);
  const [leftovers, setLeftovers] = useState<LeftoverItem[] | null>(null);
  const [loadingLeftovers, setLoadingLeftovers] = useState(false);
  const [confirmingUninstall, setConfirmingUninstall] = useState(false);

  const stage = progressEvent?.stage;
  const isBusy = stage === 'queued' || stage === 'closing' || stage === 'uninstalling' || stage === 'scanning' || stage === 'cleaning';
  const needsManual = stage === 'needs_manual';
  const isFailed = stage === 'failed';
  const showInlineMessage = (isBusy || needsManual || isFailed) && Boolean(progressEvent?.message);

  useEffect(() => {
    if (!confirmingUninstall) return;
    const timer = window.setTimeout(() => setConfirmingUninstall(false), 3500);
    return () => window.clearTimeout(timer);
  }, [confirmingUninstall]);

  useEffect(() => {
    if (isBusy || needsManual) setConfirmingUninstall(false);
  }, [isBusy, needsManual]);

  const handleToggleExpand = async () => {
    const next = !expanded;
    setExpanded(next);
    if (next && leftovers === null && bridge.isNative) {
      setLoadingLeftovers(true);
      try {
        const items = await bridge.previewLeftovers(app.id);
        setLeftovers(items);
      } catch {
        setLeftovers([]);
      } finally {
        setLoadingLeftovers(false);
      }
    }
  };

  return (
    <motion.div
      initial={{ opacity: 0, y: 10 }}
      animate={{ opacity: 1, y: 0 }}
      exit={{
        opacity: 0,
        height: 0,
        marginBottom: 0,
        scale: 0.96,
        transition: { duration: 0.28, ease: [0.32, 0.72, 0, 1] }
      }}
      className="group relative overflow-hidden rounded-xl border border-[var(--card-border)] hover:border-[var(--card-border-hover)] bg-[var(--card-bg)] hover:bg-[var(--card-bg-hover)] transition-colors duration-150 mb-2"
    >
      {/* Active progress underline */}
      {isBusy && (
        <motion.div
          className="absolute bottom-0 left-0 h-[2px] bg-sky-500 z-10"
          initial={{ width: '6%' }}
          animate={{ width: `${Math.max(8, progressEvent?.progress ?? 12)}%` }}
          transition={{ duration: 0.35 }}
        />
      )}

      <div
        onClick={handleToggleExpand}
        className="px-4 py-3 flex items-center gap-3.5 cursor-pointer"
      >
        {/* App Icon */}
        <div className="relative w-10 h-10 rounded-xl shrink-0 flex items-center justify-center overflow-hidden bg-[var(--surface-subtle)] border border-black/5 dark:border-white/8">
          {app.iconDataUrl ? (
            <img
              src={app.iconDataUrl}
              alt={app.name}
              className="w-7 h-7 object-contain drop-shadow-xs"
              draggable={false}
            />
          ) : (
            <div className={`w-full h-full bg-gradient-to-br ${pickGradient(app.name)} flex items-center justify-center text-white font-semibold text-[15px]`}>
              {app.name.trim().charAt(0).toUpperCase() || <Package className="w-4 h-4" />}
            </div>
          )}
        </div>

        {/* Metadata */}
        <div className="min-w-0 flex-1">
          <div className="flex items-center gap-2 min-w-0">
            <span className="text-[13.5px] font-semibold text-[var(--text-primary)] truncate min-w-0" title={app.name}>
              {app.name}
            </span>
            {app.version && (
              <span className="shrink-0 text-[11px] px-1.5 py-0.5 rounded-md bg-[var(--surface-subtle)] text-[var(--text-secondary)] font-mono">
                {app.version}
              </span>
            )}
            {app.source === 'Store' && (
              <span className="shrink-0 text-[10.5px] px-1.5 py-0.5 rounded-md bg-indigo-500/12 text-indigo-600 dark:text-indigo-300 font-medium">
                商店
              </span>
            )}
          </div>

          <div className="flex items-center gap-2 text-[11.5px] text-[var(--text-secondary)] mt-0.5 min-w-0">
            {showInlineMessage ? (
              <span
                className={`truncate font-medium ${
                  isFailed
                    ? 'text-rose-600 dark:text-rose-400'
                    : needsManual
                      ? 'text-amber-600 dark:text-amber-400'
                      : 'text-sky-600 dark:text-sky-400'
                }`}
                title={progressEvent?.message}
              >
                {progressEvent?.message}
              </span>
            ) : (
              <>
                {app.publisher && <span className="truncate max-w-[260px]">{app.publisher}</span>}
                {app.publisher && app.installDate && <span className="opacity-35 shrink-0">·</span>}
                {app.installDate && <span className="shrink-0 tabular-nums">{app.installDate}</span>}
              </>
            )}
          </div>
        </div>

        {/* Size */}
        <div className="text-right shrink-0 w-20 hidden sm:block">
          <div className="text-[13px] font-medium text-[var(--text-secondary)] tabular-nums">
            {formatBytes(app.sizeBytes)}
          </div>
        </div>

        {/* Actions */}
        <div className="flex items-center gap-1.5 shrink-0">
          {needsManual ? (
            <div className="flex items-center gap-1.5" onClick={(e) => e.stopPropagation()}>
              <button
                onClick={() => onUninstall(app, { interactive: true })}
                className="inline-flex items-center gap-1 px-2.5 py-1.5 rounded-lg text-[12px] font-medium bg-black/5 hover:bg-black/10 dark:bg-white/10 dark:hover:bg-white/16 text-[var(--text-primary)] transition-colors cursor-pointer"
              >
                <ExternalLink className="w-3.5 h-3.5" />
                自带卸载
              </button>
              <button
                onClick={() => onUninstall(app, { forceClean: true })}
                className="inline-flex items-center gap-1 px-2.5 py-1.5 rounded-lg text-[12px] font-medium bg-rose-500 hover:bg-rose-600 text-white shadow-xs transition-colors cursor-pointer"
              >
                <Zap className="w-3.5 h-3.5" />
                强制清理
              </button>
            </div>
          ) : (
            <motion.button
              whileTap={{ scale: 0.95 }}
              disabled={isBusy}
              onClick={(e) => {
                e.stopPropagation();
                if (confirmingUninstall) {
                  setConfirmingUninstall(false);
                  onUninstall(app);
                } else {
                  setConfirmingUninstall(true);
                }
              }}
              onBlur={() => setConfirmingUninstall(false)}
              className={`min-w-[88px] justify-center inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg text-[12px] font-medium transition-all cursor-pointer ${
                isBusy
                  ? 'bg-sky-500/12 text-sky-600 dark:text-sky-400 cursor-wait'
                  : confirmingUninstall
                    ? 'bg-rose-500 hover:bg-rose-600 text-white shadow-xs'
                    : 'bg-black/[0.045] hover:bg-rose-500 dark:bg-white/[0.07] dark:hover:bg-rose-500 text-[var(--text-primary)] hover:text-white opacity-90 group-hover:opacity-100'
              }`}
            >
              {isBusy ? (
                <>
                  <Loader2 className="w-3.5 h-3.5 animate-spin" />
                  卸载中
                </>
              ) : confirmingUninstall ? (
                <>
                  <Trash2 className="w-3.5 h-3.5" />
                  确认卸载
                </>
              ) : (
                <>
                  <Trash2 className="w-3.5 h-3.5" />
                  卸载
                </>
              )}
            </motion.button>
          )}

          <button
            type="button"
            onClick={(e) => {
              e.stopPropagation();
              handleToggleExpand();
            }}
            title={expanded ? '收起详情' : '展开详情'}
            className="p-1.5 rounded-lg text-[var(--text-muted)] hover:text-[var(--text-primary)] hover:bg-[var(--surface-subtle)] transition-colors cursor-pointer"
          >
            <motion.div animate={{ rotate: expanded ? 180 : 0 }} transition={{ duration: 0.2 }}>
              <ChevronDown className="w-4 h-4" />
            </motion.div>
          </button>
        </div>
      </div>

      {/* Expandable details */}
      <AnimatePresence initial={false}>
        {expanded && (
          <motion.div
            initial={{ height: 0, opacity: 0 }}
            animate={{ height: 'auto', opacity: 1 }}
            exit={{ height: 0, opacity: 0 }}
            transition={{ duration: 0.22, ease: [0.32, 0.72, 0, 1] }}
            className="overflow-hidden"
          >
            <div className="px-4 pb-3.5 pt-2.5 border-t border-black/5 dark:border-white/6 text-[11.5px] text-[var(--text-secondary)] space-y-2.5">
              <div className="flex items-center justify-between gap-2">
                <div className="truncate min-w-0">
                  <span className="text-[var(--text-muted)] mr-1.5">安装目录</span>
                  <span className="font-mono text-[11px] select-text cursor-text">{app.installLocation || '未知'}</span>
                </div>
                {app.installLocation && (
                  <button
                    onClick={() => bridge.openFolder(app.installLocation)}
                    className="shrink-0 inline-flex items-center gap-1 px-2 py-1 rounded-md hover:bg-[var(--surface-subtle)] text-[var(--text-primary)] transition-colors cursor-pointer"
                  >
                    <FolderOpen className="w-3.5 h-3.5" />
                    打开目录
                  </button>
                )}
              </div>

              <div>
                <div className="flex items-center gap-1.5 text-[var(--text-muted)] mb-1.5">
                  <Sparkles className="w-3.5 h-3.5 text-sky-500 shrink-0" />
                  <span>
                    关联残留
                    {leftovers && leftovers.length > 0 ? `（${leftovers.length} 项）` : ''}
                  </span>
                </div>
                {loadingLeftovers ? (
                  <div className="flex items-center gap-1.5 text-[var(--text-muted)] py-1">
                    <Loader2 className="w-3.5 h-3.5 animate-spin" /> 扫描中...
                  </div>
                ) : leftovers && leftovers.length > 0 ? (
                  <div className="max-h-40 overflow-y-auto space-y-1.5 pr-1">
                    {leftovers.map((item, idx) => (
                      <div key={idx} className="flex items-center justify-between gap-2 text-[11px]">
                        <div className="flex items-center gap-2 min-w-0">
                          <span className="shrink-0 px-1.5 py-0.5 rounded bg-[var(--surface-subtle)] text-[var(--text-muted)] text-[10px] font-medium">
                            {LEFTOVER_KIND_LABEL[item.kind] ?? item.kind}
                          </span>
                          <span className="truncate font-mono select-text cursor-text" title={item.path}>
                            {item.path}
                          </span>
                        </div>
                        {item.sizeBytes > 0 && (
                          <span className="shrink-0 text-[var(--text-muted)] tabular-nums">{formatBytes(item.sizeBytes)}</span>
                        )}
                      </div>
                    ))}
                  </div>
                ) : (
                  <div className="text-[var(--text-muted)] pl-1">无其他残留</div>
                )}
              </div>
            </div>
          </motion.div>
        )}
      </AnimatePresence>
    </motion.div>
  );
}
