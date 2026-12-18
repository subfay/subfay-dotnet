// StoreKit 2 for Subfay.Maui.
//
// StoreKit 2 is a Swift-only API, so .NET can't bind it directly. This file
// exposes a few C functions that .NET calls with P/Invoke. Results come back
// as JSON through a C callback, tagged with the caller's context number.
//
// It never decides access: it only talks to the App Store. The .NET side sends
// every transaction to the Subfay server and asks to finish it here only after
// the server accepted it.

import Foundation
import StoreKit

public typealias SFYCallback = @convention(c) (Int, UnsafePointer<CChar>?) -> Void

// MARK: - C entry points

/// Loads products. Input: JSON array of ids. Result: {"products":[...]} or {"error":"..."}.
@_cdecl("sfy_products")
public func sfy_products(_ idsJson: UnsafePointer<CChar>, _ context: Int, _ callback: SFYCallback) {
    let ids = (SFYJson.parse(String(cString: idsJson)) as? [String]) ?? []
    Task {
        do {
            let found = try await Product.products(for: Set(ids))
            SFYState.locked { for p in found { SFYState.products[p.id] = p } }
            SFYJson.send(["products": found.map { SFYJson.product($0) }], context, callback)
        } catch {
            SFYJson.send(["error": error.localizedDescription], context, callback)
        }
    }
}

/// Opens the App Store sheet. Result: {"status":"purchased|pending|cancelled|failed", "transaction":{...}, "error":"..."}.
@_cdecl("sfy_purchase")
public func sfy_purchase(_ productId: UnsafePointer<CChar>, _ accountToken: UnsafePointer<CChar>, _ context: Int, _ callback: SFYCallback) {
    let id = String(cString: productId)
    let token = UUID(uuidString: String(cString: accountToken))
    Task {
        do {
            var product = SFYState.locked { SFYState.products[id] }
            if product == nil { product = try await Product.products(for: [id]).first }
            guard let product else {
                SFYJson.send(["status": "failed", "error": "The App Store does not know product \(id)."], context, callback)
                return
            }
            var options: Set<Product.PurchaseOption> = []
            if let token { options.insert(.appAccountToken(token)) }

            switch try await product.purchase(options: options) {
            case .success(let verification):
                // An unverified transaction is not trusted here either; Subfay asks Apple about it.
                let t = SFYState.unwrap(verification)
                SFYJson.send(["status": "purchased", "transaction": SFYState.remember(t, jws: verification.jwsRepresentation)], context, callback)
            case .pending:
                SFYJson.send(["status": "pending"], context, callback)
            case .userCancelled:
                SFYJson.send(["status": "cancelled"], context, callback)
            @unknown default:
                SFYJson.send(["status": "failed", "error": "Unknown purchase result."], context, callback)
            }
        } catch StoreKitError.userCancelled {
            SFYJson.send(["status": "cancelled"], context, callback)
        } catch {
            SFYJson.send(["status": "failed", "error": error.localizedDescription], context, callback)
        }
    }
}

/// Finishes a transaction. Result: {"finished":true|false}.
@_cdecl("sfy_finish")
public func sfy_finish(_ transactionId: UnsafePointer<CChar>, _ context: Int, _ callback: SFYCallback) {
    let raw = String(cString: transactionId)
    Task {
        guard let id = UInt64(raw) else {
            SFYJson.send(["finished": false], context, callback)
            return
        }
        var transaction = SFYState.locked { SFYState.open[id] }
        if transaction == nil {
            for await result in Transaction.unfinished {
                let t = SFYState.unwrap(result)
                if t.id == id { transaction = t; break }
            }
        }
        guard let transaction else {
            SFYJson.send(["finished": false], context, callback)
            return
        }
        await transaction.finish()
        SFYState.locked { SFYState.open[id] = nil }
        SFYJson.send(["finished": true], context, callback)
    }
}

/// What this Apple ID owns now, plus anything not finished yet. With sync != 0 the
/// App Store is asked first, which may show a sign-in.
/// Result: {"transactions":[...]} or {"error":"..."}.
@_cdecl("sfy_transactions")
public func sfy_transactions(_ sync: Int32, _ context: Int, _ callback: SFYCallback) {
    Task {
        do {
            if sync != 0 { try await AppStore.sync() }
            var seen = Set<UInt64>()
            var list: [[String: Any]] = []
            for await result in Transaction.unfinished {
                let t = SFYState.unwrap(result)
                if seen.insert(t.id).inserted { list.append(SFYState.remember(t, jws: result.jwsRepresentation)) }
            }
            for await result in Transaction.currentEntitlements {
                let t = SFYState.unwrap(result)
                if seen.insert(t.id).inserted { list.append(SFYJson.transaction(t, jws: result.jwsRepresentation, unfinished: false)) }
            }
            SFYJson.send(["transactions": list], context, callback)
        } catch {
            SFYJson.send(["error": error.localizedDescription], context, callback)
        }
    }
}

/// Delivers transactions made outside a purchase call (renewals, Ask to Buy
/// approvals, purchases on another device) to the callback, one JSON object each.
@_cdecl("sfy_start_listening")
public func sfy_start_listening(_ callback: SFYCallback) {
    SFYState.locked {
        guard SFYState.updates == nil else { return }
        SFYState.updates = Task.detached {
            for await result in Transaction.updates {
                let t = SFYState.unwrap(result)
                SFYJson.send(SFYState.remember(t, jws: result.jwsRepresentation), 0, callback)
            }
        }
    }
}

// MARK: - State

enum SFYState {
    static var products: [String: Product] = [:]
    static var open: [UInt64: Transaction] = [:]
    static var updates: Task<Void, Never>?
    private static let lock = NSLock()

    static func locked<T>(_ body: () -> T) -> T {
        lock.lock()
        defer { lock.unlock() }
        return body()
    }

    static func unwrap(_ result: VerificationResult<Transaction>) -> Transaction {
        switch result {
        case .verified(let t): return t
        case .unverified(let t, _): return t
        }
    }

    /// Keeps the transaction so it can be finished later without searching.
    static func remember(_ t: Transaction, jws: String) -> [String: Any] {
        locked { open[t.id] = t }
        return SFYJson.transaction(t, jws: jws, unfinished: true)
    }
}

// MARK: - JSON

enum SFYJson {
    static func parse(_ text: String) -> Any? {
        guard let data = text.data(using: .utf8) else { return nil }
        return try? JSONSerialization.jsonObject(with: data)
    }

    static func send(_ object: [String: Any], _ context: Int, _ callback: SFYCallback) {
        let data = (try? JSONSerialization.data(withJSONObject: object)) ?? Data("{}".utf8)
        let text = String(decoding: data, as: UTF8.self)
        text.withCString { callback(context, $0) }
    }

    static func transaction(_ t: Transaction, jws: String, unfinished: Bool) -> [String: Any] {
        var d: [String: Any] = [
            "id": String(t.id),
            "originalId": String(t.originalID),
            "productId": t.productID,
            "unfinished": unfinished,
            "revoked": t.revocationDate != nil,
            "jws": jws
        ]
        if let token = t.appAccountToken { d["accountToken"] = token.uuidString }
        if let expires = t.expirationDate { d["expires"] = expires.timeIntervalSince1970 }
        return d
    }

    static func product(_ p: Product) -> [String: Any] {
        var d: [String: Any] = [
            "id": p.id,
            "name": p.displayName,
            "description": p.description,
            "displayPrice": p.displayPrice,
            "price": NSDecimalNumber(decimal: p.price).stringValue,
            "currency": p.priceFormatStyle.currencyCode,
            "type": kind(p.type)
        ]
        if let period = p.subscription?.subscriptionPeriod { d["period"] = iso(period) }
        return d
    }

    private static func kind(_ type: Product.ProductType) -> String {
        switch type {
        case .autoRenewable, .nonRenewable: return "subscription"
        case .consumable: return "consumable"
        case .nonConsumable: return "nonConsumable"
        default: return "unknown"
        }
    }

    private static func iso(_ period: Product.SubscriptionPeriod) -> String {
        switch period.unit {
        case .day: return "P\(period.value)D"
        case .week: return "P\(period.value)W"
        case .month: return "P\(period.value)M"
        case .year: return "P\(period.value)Y"
        @unknown default: return "P\(period.value)D"
        }
    }
}
