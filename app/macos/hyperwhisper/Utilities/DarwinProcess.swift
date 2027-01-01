//
//  DarwinProcess.swift
//  hyperwhisper
//

import AppKit
import Darwin
import Foundation

enum DarwinProcess {

    /// True while a process with this pid exists. `EPERM` means it exists but
    /// belongs to another user, which still counts as alive.
    static func isAlive(_ pid: pid_t) -> Bool {
        guard pid > 0 else { return false }
        if kill(pid, 0) == 0 { return true }
        return errno != ESRCH
    }

    /// When the process now holding `pid` started, from `sysctl`
    /// `KERN_PROC_PID`. `nil` when there is no such process or the call fails.
    static func startTime(_ pid: pid_t) -> Date? {
        guard pid > 0 else { return nil }
        var mib: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_PID, pid]
        let mibCount = UInt32(mib.count)
        var info = kinfo_proc()
        var size = MemoryLayout<kinfo_proc>.stride
        guard sysctl(&mib, mibCount, &info, &size, nil, 0) == 0,
              size >= MemoryLayout<kinfo_proc>.stride,
              info.kp_proc.p_pid == pid
        else { return nil }
        let started = info.kp_proc.p_starttime
        guard started.tv_sec > 0 else { return nil }
        return Date(timeIntervalSince1970: TimeInterval(started.tv_sec) + TimeInterval(started.tv_usec) / 1_000_000)
    }

    /// Whether another copy of this app (same bundle identifier, another pid)
    /// is running. With no bundle identifier the answer is unknown, so it
    /// reports `true`, which keeps pre-#1484 folders.
    static func anotherCopyOfThisAppIsRunning() -> Bool {
        guard let bundleID = Bundle.main.bundleIdentifier else { return true }
        let me = getpid()
        return NSRunningApplication.runningApplications(withBundleIdentifier: bundleID)
            .contains { $0.processIdentifier != me }
    }
}
