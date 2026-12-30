//! Both bindings check every imported function at startup. Even an unused
//! session constructor left in a binding can break ordinary batch dictation.
#[test]
fn desktop_bindings_drop_live_sessions_but_keep_the_reconnect_contract() {
    for (name, binding) in [
        (
            "C#",
            include_str!("../../../bindings/csharp/hyperwhisper_core.cs"),
        ),
        (
            "Swift",
            include_str!("../../../bindings/swift/hyperwhisper_core.swift"),
        ),
    ] {
        assert!(binding.contains("HwLiveReconnect"), "{name} lost reconnect");
        assert!(
            binding.contains("HwLiveUpgradeRefusal"),
            "{name} lost refusal reasons"
        );
        for retired in [
            "HwLiveSession",
            "HwWordAgreementSession",
            "HwBoundedAgreementSession",
            "fn_func_live_supports_vocabulary",
        ] {
            assert!(!binding.contains(retired), "{name} still binds {retired}");
        }
    }
}
