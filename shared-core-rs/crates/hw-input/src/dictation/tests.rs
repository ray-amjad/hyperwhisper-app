//! Unit tests for the dictation coordinator. The cross-platform behaviour is
//! pinned by shared-conformance/dictation-flow-vectors.json (run from hw-core);
//! these cover the table-wide rules no single vector can.

use super::*;

const OUTCOMES: [DictationEvent; 18] = [
    DictationEvent::RecordingStarted,
    DictationEvent::RecordingStartFailed,
    DictationEvent::StartCancelled,
    DictationEvent::LiveStreamEnded,
    DictationEvent::DurationLimitReached,
    DictationEvent::RecordingStopped,
    DictationEvent::RecordingStopFailed,
    DictationEvent::SpeechDetected,
    DictationEvent::NoSpeechDetected,
    DictationEvent::TranscriptionSucceeded,
    DictationEvent::TranscriptionEmpty,
    DictationEvent::TranscriptionFailed,
    DictationEvent::TranscriptionCancelled,
    DictationEvent::PostProcessSucceeded,
    DictationEvent::PostProcessFailed,
    DictationEvent::InsertFinished,
    DictationEvent::HistorySaved,
    DictationEvent::HistorySaveFailed,
];

fn in_phase(phase: DictationPhase, kind: DictationKind) -> DictationState {
    DictationState {
        phase,
        kind,
        insert_text: true,
        ..DictationState::default()
    }
}

#[test]
fn idle_ignores_every_outcome() {
    let config = DictationConfig::default();
    for event in OUTCOMES.iter().copied().chain([DictationEvent::Cancelled]) {
        let out = step(&DictationState::default(), &config, event, 0);
        assert_eq!(out.state, DictationState::default(), "{event:?}");
        assert!(out.effects.is_empty(), "{event:?}");
    }
}

#[test]
fn at_most_one_insert_per_session() {
    // Feed every outcome in every order-insensitive way: replaying any outcome
    // twice must never produce a second insert.
    let config = DictationConfig {
        post_process: true,
        ..DictationConfig::default()
    };
    for kind in [DictationKind::Batch, DictationKind::Streaming] {
        let mut state = step(
            &DictationState::default(),
            &config,
            if kind == DictationKind::Batch {
                DictationEvent::ToggleDown
            } else {
                DictationEvent::StreamingDown
            },
            0,
        )
        .state;
        let mut inserts = 0;
        for round in 0..3 {
            for event in [
                DictationEvent::RecordingStarted,
                DictationEvent::ToggleUp,
                DictationEvent::ToggleDown,
                DictationEvent::StreamingDown,
                DictationEvent::RecordingStopped,
                DictationEvent::TranscriptionSucceeded,
                DictationEvent::PostProcessSucceeded,
                DictationEvent::PostProcessFailed,
                DictationEvent::InsertFinished,
            ] {
                let out = step(&state, &config, event, 1_000 * (round + 1));
                inserts += out
                    .effects
                    .iter()
                    .filter(|e| {
                        matches!(e, DictationEffect::InsertRaw | DictationEffect::InsertPostProcessed)
                    })
                    .count();
                state = out.state;
            }
        }
        assert_eq!(inserts, 1, "{kind:?}");
    }
}

#[test]
fn every_terminal_outcome_returns_to_idle() {
    let config = DictationConfig::default();
    let cases = [
        (DictationPhase::Starting, DictationEvent::RecordingStartFailed),
        (DictationPhase::Starting, DictationEvent::StartCancelled),
        (DictationPhase::Stopping, DictationEvent::RecordingStopFailed),
        (DictationPhase::CheckingSpeech, DictationEvent::NoSpeechDetected),
        (DictationPhase::Transcribing, DictationEvent::TranscriptionEmpty),
        (DictationPhase::Transcribing, DictationEvent::TranscriptionFailed),
        (DictationPhase::Transcribing, DictationEvent::TranscriptionCancelled),
        (DictationPhase::Saving, DictationEvent::HistorySaved),
        (DictationPhase::Saving, DictationEvent::HistorySaveFailed),
        (DictationPhase::Recording, DictationEvent::Cancelled),
        (DictationPhase::Inserting, DictationEvent::Cancelled),
    ];
    for (phase, event) in cases {
        let out = step(&in_phase(phase, DictationKind::Batch), &config, event, 0);
        assert_eq!(out.state.phase, DictationPhase::Idle, "{phase:?} {event:?}");
    }
}

#[test]
fn toggle_held_survives_reset_and_toggle_up_clears_it() {
    let config = DictationConfig::default();
    let mut state = in_phase(DictationPhase::Transcribing, DictationKind::Batch);
    state.toggle_held = true;
    let out = step(&state, &config, DictationEvent::TranscriptionFailed, 0);
    assert!(out.state.toggle_held);
    let out = step(&out.state, &config, DictationEvent::ToggleUp, 0);
    assert!(!out.state.toggle_held);
    assert!(out.effects.is_empty());
}

#[test]
fn session_choices_are_frozen_at_start() {
    let start = DictationConfig {
        post_process: true,
        insert_text: true,
        ..DictationConfig::default()
    };
    let later = DictationConfig {
        post_process: false,
        insert_text: false,
        ..DictationConfig::default()
    };
    let mut state = step(&DictationState::default(), &start, DictationEvent::ToggleDown, 0).state;
    for event in [
        DictationEvent::RecordingStarted,
        DictationEvent::ChangeModePressed,
        DictationEvent::ToggleUp,
        DictationEvent::ToggleDown,
        DictationEvent::RecordingStopped,
    ] {
        state = step(&state, &later, event, 0).state;
    }
    let out = step(&state, &later, DictationEvent::TranscriptionSucceeded, 0);
    assert_eq!(out.effects, vec![DictationEffect::PostProcess]);
}

#[test]
fn wire_names_round_trip() {
    for event in DictationEvent::ALL {
        assert_eq!(DictationEvent::from_wire(event.wire_name()), Some(event));
    }
    for phase in ALL_PHASES {
        assert_eq!(DictationPhase::from_wire(phase.wire_name()), Some(phase));
    }
}

#[test]
fn no_outcome_moves_a_session_whose_cancel_is_pending() {
    let config = DictationConfig {
        post_process: true,
        ..DictationConfig::default()
    };
    for phase in [
        DictationPhase::Stopping,
        DictationPhase::CheckingSpeech,
        DictationPhase::Transcribing,
        DictationPhase::PostProcessing,
    ] {
        let state = DictationState {
            cancel_requested: true,
            post_process: true,
            ..in_phase(phase, DictationKind::Batch)
        };
        for event in OUTCOMES {
            let out = step(&state, &config, event, 0);
            assert_eq!(out.state, state, "{phase:?} {event:?}");
            assert!(out.effects.is_empty(), "{phase:?} {event:?}");
        }
        let out = step(&state, &config, DictationEvent::Cancelled, 0);
        assert_eq!(out.state.phase, DictationPhase::Idle);
    }
}
