//
//  DarwinProcessTests.swift
//  hyperwhisperTests
//

import Darwin
import Foundation
import Testing

@testable import HyperWhisper

struct DarwinProcessTests {

    @Test func aPidOfZeroOrBelowIsNotALiveProcess() {
        #expect(!DarwinProcess.isAlive(0))
        #expect(!DarwinProcess.isAlive(-1))
        #expect(DarwinProcess.isAlive(ProcessInfo.processInfo.processIdentifier))
    }

    @Test func theRealLivenessCheckSeesThisProcessAndNotABogusPid() {
        #expect(DarwinProcess.isAlive(getpid()))
        #expect(!DarwinProcess.isAlive(0))
        #expect(!DarwinProcess.isAlive(-1))
        // Far above macOS's pid ceiling (99,998), so no process can hold it.
        #expect(!DarwinProcess.isAlive(Int32.max))
    }

    @Test func theRealStartTimeOfThisProcessIsInThePastAndABogusPidHasNone() throws {
        let started = try #require(DarwinProcess.startTime(getpid()))
        #expect(started <= Date())
        #expect(started > Date(timeIntervalSinceNow: -7 * 24 * 60 * 60))
        #expect(DarwinProcess.startTime(0) == nil)
        #expect(DarwinProcess.startTime(-1) == nil)
        #expect(DarwinProcess.startTime(Int32.max) == nil)
    }
}
