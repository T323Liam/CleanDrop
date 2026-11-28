export interface InstalledApp {
  id: string;
  name: string;
  publisher: string;
  version: string;
  installDate: string;
  sizeBytes: number;
  source: 'Desktop' | 'Store';
  installerType: string;
  silentSupported: boolean;
  installLocation: string;
  uninstallString: string;
  quietUninstallString: string;
  displayIcon: string;
  registryKeyPath: string;
  packageFullName: string;
  iconDataUrl?: string | null;
}

export interface LeftoverItem {
  kind: 'File' | 'Directory' | 'Registry';
  path: string;
  sizeBytes: number;
}

export type UninstallStage =
  | 'queued'
  | 'closing'
  | 'uninstalling'
  | 'scanning'
  | 'cleaning'
  | 'completed'
  | 'needs_manual'
  | 'failed';

export interface UninstallProgressEvent {
  type: 'uninstall.progress';
  appId: string;
  appName: string;
  stage: UninstallStage;
  progress: number;
  message: string;
  freedBytes: number;
  leftoverCount: number;
  snapshotId?: string | null;
}

export interface CleanupSnapshot {
  id: string;
  appName: string;
  publisher: string;
  timestamp: string;
  freedBytes: number;
  recycledPaths: string[];
  registryBackupFiles: string[];
  registryKeysRemoved: string[];
  restored: boolean;
}
