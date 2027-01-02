import { fileIo as fs, picker } from '@kit.CoreFileKit';
import { common } from '@kit.AbilityKit';
import shell from 'liblwsmf_shell.so';

const ZIP_LIMIT: number = 256 * 1024 * 1024;
const SAVE_LIMIT: number = 32 * 1024 * 1024;

async function copySave(source: string, target: string): Promise<void> {
  const input = await fs.open(source, fs.OpenMode.READ_ONLY);
  try {
    const stat = await fs.stat(input.fd);
    if (!stat.isFile() || stat.size < 4 || stat.size > ZIP_LIMIT) throw new Error('Invalid save size');
    const output = await fs.open(target, fs.OpenMode.WRITE_ONLY | fs.OpenMode.CREATE | fs.OpenMode.TRUNC);
    try {
      const buffer = new ArrayBuffer(65536);
      let total = 0;
      while (total < stat.size) {
        const count = await fs.read(input.fd, buffer);
        if (count <= 0 || total + count > stat.size) throw new Error('Save changed during copy');
        if (total === 0 && stat.size > SAVE_LIMIT &&
          (count < 4 || new DataView(buffer).getUint32(0) !== 0x504b0304)) {
          throw new Error('Not a save archive');
        }
        if (await fs.write(output.fd, buffer, { length: count }) !== count) throw new Error('Short write');
        total += count;
      }
    } finally {
      await fs.close(output);
    }
  } finally {
    await fs.close(input);
  }
}

@Entry
@Component
struct Index {
  private busy: boolean = false;

  private async pickSave(exporting: boolean): Promise<void> {
    if (this.busy) return;
    const context = this.getUIContext().getHostContext() as common.UIAbilityContext;
    const staged = context.filesDir + '/transfer.tmp';
    this.busy = true;
    try {
      const documents = new picker.DocumentViewPicker(context);
      let uris: Array<string>;
      if (exporting) {
        const save = new picker.DocumentSaveOptions();
        save.newFileNames = ['LWSMF.zip'];
        uris = await documents.save(save);
      } else {
        const select = new picker.DocumentSelectOptions();
        select.maxSelectNumber = 1;
        uris = await documents.select(select);
      }
      if (uris.length !== 1 || !uris[0].startsWith('file://')) return;
      if (await fs.access(staged)) await fs.unlink(staged);
      if (!exporting) await copySave(uris[0], staged);
      if (!shell.transferSave(exporting)) throw new Error('Save rejected');
      if (exporting) await copySave(staged, uris[0]);
    } catch {
      this.getUIContext().getPromptAction().showToast({ message: 'Save transfer failed' });
    } finally {
      this.busy = false;
      if (await fs.access(staged)) await fs.unlink(staged);
    }
  }

  @Builder
  saveMenu() {
    Menu() {
      MenuItem({ content: 'Import save' }).onClick(() => { this.pickSave(false); })
      MenuItem({ content: 'Export save' }).onClick(() => { this.pickSave(true); })
    }
  }

  build() {
    XComponent({ id: 'game', type: XComponentType.SURFACE, libraryname: 'lwsmf_shell' })
      .width('100%')
      .height('100%')
      .bindContextMenu(this.saveMenu, ResponseType.LongPress)
  }
}
