#pragma once
#import <UIKit/UIKit.h>
#include <stdbool.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

const char *lwsmf_shell_version(void);
int lwsmf_shell_ios_main(int argc, char *argv[]);
void lwsmf_shell_set_insets(uint32_t left, uint32_t top, uint32_t right, uint32_t bottom);
bool lwsmf_shell_set_lan_ipv4_hint(uint32_t address);
void lwsmf_shell_on_audio_focus(bool focused);
void lwsmf_shell_on_lifecycle(uint32_t tag);
bool lwsmf_shell_import_save(const char *path);
bool lwsmf_shell_export_save(const char *path);

void lwsmf_ios_attach(UIViewController *controller);
void lwsmf_ios_refresh_lan(void);
void lwsmf_ios_pick_save(bool exporting);

#ifdef __cplusplus
}
#endif
