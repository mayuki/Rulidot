// Host-side checks for the isolated emulator property service. Use a
// private memory area and never open the Android socket or relabel files.
#define main property_service_main
#include "../properties.c"
#undef main
#include <assert.h>

int main(void)
{
#ifdef RULIDROID_API37
    assert(permitted(0, "hwservicemanager.disabled"));
    assert(!permitted(1000, "hwservicemanager.disabled"));
    assert(permitted(0, "zygote.zygote_next.server_ready"));
    assert(!permitted(1000, "zygote.zygote_next.server_ready"));
    assert(!permitted(10001, "zygote.zygote_next.server_ready"));
    assert(!permitted(0, "zygote.other.server_ready"));
    assert(permitted(1000, "crashrecovery.rescue_boot_count"));
    assert(!permitted(10001, "crashrecovery.rescue_boot_count"));
#else
    assert(!permitted(0, "hwservicemanager.disabled"));
    assert(!permitted(0, "zygote.zygote_next.server_ready"));
#endif
    assert(permitted(1036, "logd.ready"));
    assert(!permitted(1036, "ro.adb.secure"));
    assert(!permitted(2000, "logd.ready"));
    assert(!permitted(2000, "service.adb.root"));
    const char *keys[] = { "sys.boot_completed", "sys.user.0.ce_available", "debug.tracing.screen_state",
                           "persist.sys.device_provisioned", "ro.organization_owned", "sys.fuse.transcode_enabled",
                           "debug.tracing.battery_stats.audio" };
    for (size_t i = 0; i < sizeof(keys) / sizeof(keys[0]); i++) {
        assert(permitted(1000, keys[i]));
        assert(!permitted(0, keys[i]));
        assert(!permitted(10001, keys[i]));
    }
    assert(!permitted(1000, "ro.organization_owned.extra"));
    assert(!permitted(1000, "persist.sys.device_provisioned.extra"));
    assert(!permitted(1000, "sys.fuse.transcode_enabled.extra"));
    assert(!permitted(1000, "debug.tracing.battery_stats.audio.extra"));
    assert(!permitted(1000, "ro.boot.verifiedbootstate"));
    assert(permitted(1000, "cache_key.system_server.accounts_data"));
    assert(!permitted(1000, "cache_key.system_server."));
    assert(!permitted(1000, "cache_key.system_serverXaccounts_data"));
    assert(!permitted(10001, "cache_key.system_server.accounts_data"));
    assert(relabel_user_storage("/system") != 0);
    assert(relabel_user_storage("/data/system_ce/0/../1") != 0);

    static struct property_area test_area;
    area = &test_area;
    area->used = sizeof(struct node) + sizeof(((struct property *)0)->value);
    assert(put("ro.organization_owned", "false") == 0);
    assert(put("ro.organization_owned", "true") != 0);
    assert(put("persist.sys.device_provisioned", "0") == 0);
    assert(put("persist.sys.device_provisioned", "1") == 0);
    puts("Property UID, namespace and write-once checks passed");
}
