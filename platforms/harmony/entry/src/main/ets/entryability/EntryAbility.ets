import { UIAbility } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import shell from 'liblwsmf_shell.so';

export default class EntryAbility extends UIAbility {
  private configured: boolean = false;

  onCreate(): void {
    this.configured = shell.setFilesDir(this.context.filesDir);
    if (!this.configured) {
      this.context.terminateSelf();
    }
  }

  async onWindowStageCreate(stage: window.WindowStage): Promise<void> {
    if (!this.configured) return;
    try {
      const mainWindow = await stage.getMainWindow();
      await mainWindow.setPreferredOrientation(window.Orientation.AUTO_ROTATION_LANDSCAPE);
      await mainWindow.setWindowLayoutFullScreen(true);
      await mainWindow.setWindowSystemBarEnable([]);
      await stage.loadContent('pages/Index');
    } catch {
      this.context.terminateSelf();
    }
  }

  onForeground(): void {
    if (this.configured) shell.setForeground(true);
  }

  onBackground(): void {
    if (this.configured) shell.setForeground(false);
  }
}
