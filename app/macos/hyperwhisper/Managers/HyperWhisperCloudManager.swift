//
//  HyperWhisperCloudManager.swift
//  hyperwhisper
//
//  HYPERWHISPER CLOUD MANAGER
//  Manages credit balance fetching and caching for HyperWhisper Cloud service.
//
//  RESPONSIBILITIES:
//  - Fetch credit balance from Cloudflare Worker
//  - Cache balance locally to reduce API calls
//  - Provide UI-friendly credit information
//  - Handle errors and network failures gracefully
//
//  USAGE:
//  - Called by settings UI to display credit balance
//  - Called by HyperWhisperCloudProvider before transcription
//  - Automatically refreshes stale cache
//

import Foundation
import SwiftUI

/// Manager for HyperWhisper Cloud credit operations
@MainActor
class HyperWhisperCloudManager: ObservableObject {

    // MARK: - Published Properties

    /// Current credit balance (nil if not yet fetched)
    @Published var credits: HyperWhisperCloudCredits?

    /// Whether a credit fetch is in progress
    @Published var isFetchingCredits: Bool = false

    /// Last error encountered during credit fetch
    @Published var lastError: String?

    // MARK: - Private Properties

    /// License manager for getting device ID / license key
    private let licenseManager: LicenseManager

    /// Sends one credit request and returns the raw reply.
    typealias CreditTransport = (URLRequest) async throws -> (Data, URLResponse)

    /// The credit request goes through here. Production uses a URLSession
    /// built in `init`; tests pass a scripted reply (#687).
    private let transport: CreditTransport

    /// Cache timestamp to avoid excessive API calls
    private var lastFetchTime: Date?

    /// Cache duration (60 seconds)
    private let cacheDuration: TimeInterval = 60

    /// Observer token for license status changes
    private var licenseStatusObserver: NSObjectProtocol?

    // MARK: - Initialization

    init(licenseManager: LicenseManager, transport: CreditTransport? = nil) {
        self.licenseManager = licenseManager

        let session = URLSession(
            configuration: Self.makeSessionConfiguration(),
            delegate: AccountKeyRedirectGuard(),
            delegateQueue: nil
        )
        self.transport = transport ?? { try await session.data(for: $0) }

        // OBSERVER SETUP: Listen for license status changes
        // When the user activates or deactivates a license, we need to invalidate our credit cache
        // because the identifier changes (license_key ↔ device_id), which means different credit pools
        //
        // Flow:
        // 1. User deactivates license in LicenseSettingsSection
        // 2. LicenseManager.clearLicense() posts .licenseStatusChanged notification
        // 3. This observer receives the notification
        // 4. We invalidate the cache by setting lastFetchTime = nil
        // 5. Next credit fetch will query the server with the new identifier (device_id)
        // 6. UI shows correct trial credits instead of stale licensed credits
        setupLicenseObserver()
    }

    /// Short timeouts for credit checks, and no URL cache (#1491): the credits
    /// GET carries the account key in its `Authorization` header, and a GET is
    /// exactly what a `.default` session's on-disk cache keeps.
    nonisolated static func makeSessionConfiguration() -> URLSessionConfiguration {
        let config = URLSessionConfiguration.credentialBearing
        config.timeoutIntervalForRequest = 10.0
        config.timeoutIntervalForResource = 15.0
        return config
    }

    /// Sets up observer for license status changes
    /// This ensures credit cache is invalidated when license status changes
    private func setupLicenseObserver() {
        licenseStatusObserver = NotificationCenter.default.addObserver(
            forName: .licenseStatusChanged,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            guard let self = self else { return }

            // CACHE INVALIDATION: License status changed, so identifier changed
            // We must invalidate our cached credits because they're tied to the old identifier
            //
            // Run on MainActor since HyperWhisperCloudManager is @MainActor
            // and we're modifying @Published properties
            Task { @MainActor in
                self.invalidateCache()

                // Clear the credits display immediately to avoid showing stale data
                // This provides instant feedback that the license status change affected credits
                self.credits = nil

                AppLogger.network.info("HyperWhisper Cloud cache invalidated due to license status change")
            }
        }
    }

    deinit {
        // Clean up observer when manager is deallocated
        if let licenseStatusObserver {
            NotificationCenter.default.removeObserver(licenseStatusObserver)
        }
    }

    // MARK: - Public Methods

    /// Fetches credit balance from HyperWhisper Cloud
    /// Uses cache if recent fetch exists (within cacheDuration)
    ///
    /// - Parameter forceRefresh: If true, bypass cache and fetch fresh data
    /// - Returns: Credit balance or throws error
    func fetchCredits(forceRefresh: Bool = false) async throws -> HyperWhisperCloudCredits {
        try await fetchCredits(forceRefresh: forceRefresh, identifierOverride: nil)
    }

    /// Forces the Fly backend to refresh the shared license-verdict cache for
    /// the exact key that will be used by a recovered transcription request.
    ///
    /// This intentionally goes through `/usage?force_refresh=true`: that route
    /// revalidates against the licensing API and overwrites the same Redis entry
    /// consumed by `/transcribe` and `/post-process`.
    func refreshServerLicenseCache(for identifier: String) async throws {
        let refreshed = try await fetchCredits(forceRefresh: true, identifierOverride: identifier)
        guard refreshed.isLicensed else {
            throw HyperWhisperCloudError.invalidResponse("Server license-cache refresh did not confirm a licensed account")
        }
    }

    private func fetchCredits(
        forceRefresh: Bool,
        identifierOverride: String?
    ) async throws -> HyperWhisperCloudCredits {
        // Check cache first
        if identifierOverride == nil,
           !forceRefresh,
           let cachedCredits = credits,
           let lastFetch = lastFetchTime,
           Date().timeIntervalSince(lastFetch) < cacheDuration {
            AppLogger.network.debug("Using cached HyperWhisper Cloud credits")
            return cachedCredits
        }

        // Update UI state
        isFetchingCredits = true
        lastError = nil

        defer {
            isFetchingCredits = false
        }

        do {
            // Get identifier from license manager
            // (an override is always an account key)
            let identifier: String
            let isLicensed: Bool
            if let identifierOverride {
                identifier = identifierOverride
                isLicensed = true
            } else {
                let current = licenseManager.getTranscriptionIdentifier()
                identifier = current.identifier
                isLicensed = current.isLicensed
            }

            // Text that cannot be a key is not a legal header value either: it gets
            // the server's answer to an unknown key, without a request.
            if isLicensed, !LicenseKeyFormat.isPlausible(identifier) {
                throw HyperWhisperCloudError.serverError("The provided license key is invalid or expired")
            }

            // Build request URL with optional force_refresh parameter
            // When forceRefresh is true, the backend will bypass its cache and fetch fresh data
            // The account key goes in the Authorization header below, never in the
            // URL, which ends up in logs (#2012). Only a device id is a query param.
            var urlString = "\(NetworkConfig.hyperwhisperCloudURL)\(NetworkConfig.hyperwhisperCloudCreditsEndpoint)"
            if !isLicensed {
                urlString += "?identifier=\(identifier)"
            }
            if forceRefresh {
                urlString += isLicensed ? "?force_refresh=true" : "&force_refresh=true"
            }
            guard let url = URL(string: urlString) else {
                throw HyperWhisperCloudError.invalidResponse("Invalid URL")
            }

            var request = URLRequest(url: url)
            request.httpMethod = "GET"
            request.setValue("application/json", forHTTPHeaderField: "Accept")
            request.setValue("HyperWhisper/\(Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.0")",
                           forHTTPHeaderField: "User-Agent")
            HyperWhisperClientInfo.apply(to: &request)
            if isLicensed {
                request.setValue("Bearer \(LicenseKeyFormat.normalized(identifier))", forHTTPHeaderField: "Authorization")
            }

            // Do NOT log the request headers or the full URL: they carry the account key (a
            // paid-service bearer credential) or the device id, and `.public` os_log entries
            // persist to disk / sysdiagnose. Log host + forceRefresh only.
            let logHost = url.host() ?? "?"
            AppLogger.network.info("Fetching HyperWhisper Cloud credits · host=\(logHost, privacy: .public) · forceRefresh=\(forceRefresh, privacy: .public)")

            // Perform request
            let (data, response) = try await transport(request)

            // Check HTTP status
            guard let httpResponse = response as? HTTPURLResponse else {
                throw HyperWhisperCloudError.invalidResponse("Invalid response")
            }

            guard httpResponse.statusCode == 200 else {
                // Try to parse error message
                if let errorJson = try? JSONDecoder().decode([String: String].self, from: data),
                   let errorMessage = errorJson["message"] ?? errorJson["error"] {
                    throw HyperWhisperCloudError.serverError(errorMessage)
                }
                throw HyperWhisperCloudError.serverError("HTTP \(httpResponse.statusCode)")
            }

            // Decode response
            let decoder = JSONDecoder()
            let fetchedCredits = try decoder.decode(HyperWhisperCloudCredits.self, from: data)

            // Update cache
            self.credits = fetchedCredits
            self.lastFetchTime = Date()

            AppLogger.network.info("HyperWhisper Cloud credits fetched · remaining=\(fetchedCredits.creditsRemaining, privacy: .public) · minutes=\(fetchedCredits.minutesRemaining, privacy: .public)")

            return fetchedCredits

        } catch is CancellationError {
            throw CancellationError()
        } catch {
            if Self.isCancellationError(error) {
                throw CancellationError()
            }

            if let cloudError = error as? HyperWhisperCloudError {
                lastError = cloudError.localizedDescription
                throw cloudError
            }

            let errorMessage = "Failed to fetch credits: \(error.localizedDescription)"
            lastError = errorMessage
            AppLogger.network.error("HyperWhisper Cloud credit fetch failed · error=\(AppLogger.errorSummary(error), privacy: .public)")
            if error is URLError {
                throw HyperWhisperCloudError.transientNetwork(error.localizedDescription)
            }
            if error is DecodingError {
                throw HyperWhisperCloudError.invalidResponse(error.localizedDescription)
            }
            throw HyperWhisperCloudError.transientNetwork(error.localizedDescription)
        }
    }

    nonisolated static func isCancellationError(_ error: Error) -> Bool {
        if error is CancellationError {
            return true
        }

        let nsError = error as NSError
        return (nsError.domain == NSURLErrorDomain && nsError.code == NSURLErrorCancelled)
            || Task.isCancelled
    }

    /// Refreshes credit balance (bypasses cache)
    func refreshCredits() async {
        do {
            _ = try await fetchCredits(forceRefresh: true)
        } catch {
            // Error already logged and stored in lastError
        }
    }

    /// Refreshes credit balance for a specific identifier instead of the one the
    /// license manager currently reports.
    ///
    /// Onboarding needs this to show the balance of a key that has been verified
    /// but not yet activated on this Mac, where the default identity is still the
    /// anonymous device id.
    ///
    /// Like every other path through the private fetch, this publishes `credits`
    /// and `lastFetchTime` for the override identity; both are corrected by the
    /// next default refresh once the license is activated.
    func refreshCredits(identifierOverride: String) async {
        do {
            _ = try await fetchCredits(forceRefresh: true, identifierOverride: identifierOverride)
        } catch {
            // Error already logged and stored in lastError
        }
    }

    /// Invalidates the credit cache (forces next fetch to retrieve fresh data)
    func invalidateCache() {
        lastFetchTime = nil
        AppLogger.network.debug("HyperWhisper Cloud credit cache invalidated")
    }

    /// Returns formatted credit balance for UI display
    var formattedBalance: String {
        guard let credits = credits else {
            return "Loading..."
        }
        return credits.formattedBalance
    }
}
