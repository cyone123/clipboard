// One instance per paired identity and address. Cache only the validated hello,
// never the challenge, request signature or proof of a successful exchange.
@MainActor
public final class LANVerification {
    private var verifiedUntil: ContinuousClock.Instant?
    private var pending: Task<Void, Error>?
    private var generation = 0

    public init() {}

    public func invalidate() {
        generation += 1
        pending?.cancel()
        pending = nil
        verifiedUntil = nil
    }

    public func verify(_ check: @escaping @MainActor () async throws -> Void) async throws {
        try Task.checkCancellation()
        if let verifiedUntil, verifiedUntil > .now { return }
        let current = generation
        if let pending {
            try await pending.value
        } else {
            let task = Task {
                try await check()
                try Task.checkCancellation()
            }
            pending = task
            defer { if generation == current { pending = nil } }
            try await task.value
            if generation == current {
                verifiedUntil = ContinuousClock.now.advanced(by: .seconds(15))
            }
        }
        guard generation == current else { throw CancellationError() }
        try Task.checkCancellation()
    }
}
