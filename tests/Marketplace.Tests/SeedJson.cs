namespace SupportPilot.Marketplace.Tests;

/// <summary>Small inline seeds for tests that need an exact shape.</summary>
internal static class SeedJson
{
    /// <summary>
    /// The smallest seed that follows every rule: tenant <c>t1</c> with one client, one freelancer, an
    /// order, an OnHold payment and a Resolved dispute; tenant <c>t2</c> with one client only.
    /// </summary>
    public const string MinimalValid = """
        {
          "tenants": [
            {
              "tenantId": "t1",
              "users": [
                { "id": "u-c", "displayName": "Client One", "role": "Client", "country": "IE", "joinedAt": "2026-01-01T00:00:00Z" },
                { "id": "u-f", "displayName": "Freelancer One", "role": "Freelancer", "country": "FR", "joinedAt": "2026-01-02T00:00:00Z" }
              ],
              "orders": [
                { "id": "o-1", "clientId": "u-c", "freelancerId": "u-f", "title": "Work", "amount": 10.50, "currency": "USD", "status": "Delivered", "createdAt": "2026-02-01T00:00:00Z", "dueAt": "2026-02-10T00:00:00Z", "deliveredAt": "2026-02-09T00:00:00Z" }
              ],
              "payments": [
                { "id": "p-1", "orderId": "o-1", "amount": 10.50, "currency": "USD", "status": "OnHold", "createdAt": "2026-02-01T00:00:00Z", "holdReason": "Review window", "expectedReleaseAt": "2026-02-16T00:00:00Z" }
              ],
              "disputes": [
                { "id": "d-1", "orderId": "o-1", "openedById": "u-c", "reason": "Late", "status": "Resolved", "openedAt": "2026-02-11T00:00:00Z", "resolvedAt": "2026-02-12T00:00:00Z", "resolution": "Partial refund" }
              ]
            },
            {
              "tenantId": "t2",
              "users": [
                { "id": "u-x", "displayName": "Other Client", "role": "Client", "country": "DE", "joinedAt": "2026-01-03T00:00:00Z" }
              ],
              "orders": [],
              "payments": [],
              "disputes": []
            }
          ]
        }
        """;

    /// <summary>
    /// One tenant <c>h</c> for history ordering. Records are deliberately out of date order.
    /// c1 orders: o2 (Mar 1), o4 (Feb 15), o1 (Jan 10); disputes on them: d4 (Mar 5), d2 (Feb 20), d1 (Jan 20).
    /// f1 orders: o4, o3 (Feb 1), o1; disputes on them: d2, d3 (Feb 10), d1. c3 has no orders.
    /// </summary>
    public const string History = """
        {
          "tenants": [
            {
              "tenantId": "h",
              "users": [
                { "id": "c1", "displayName": "Client A", "role": "Client", "country": "IE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "c2", "displayName": "Client B", "role": "Client", "country": "IE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "c3", "displayName": "Client C", "role": "Client", "country": "IE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "f1", "displayName": "Freelancer A", "role": "Freelancer", "country": "FR", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "f2", "displayName": "Freelancer B", "role": "Freelancer", "country": "FR", "joinedAt": "2025-01-01T00:00:00Z" }
              ],
              "orders": [
                { "id": "o1", "clientId": "c1", "freelancerId": "f1", "title": "One", "amount": 1, "currency": "USD", "status": "Completed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z", "deliveredAt": "2026-01-19T00:00:00Z" },
                { "id": "o3", "clientId": "c2", "freelancerId": "f1", "title": "Three", "amount": 3, "currency": "USD", "status": "Disputed", "createdAt": "2026-02-01T00:00:00Z", "dueAt": "2026-02-10T00:00:00Z" },
                { "id": "o2", "clientId": "c1", "freelancerId": "f2", "title": "Two", "amount": 2, "currency": "USD", "status": "Disputed", "createdAt": "2026-03-01T00:00:00Z", "dueAt": "2026-03-10T00:00:00Z" },
                { "id": "o4", "clientId": "c1", "freelancerId": "f1", "title": "Four", "amount": 4, "currency": "USD", "status": "Disputed", "createdAt": "2026-02-15T00:00:00Z", "dueAt": "2026-02-25T00:00:00Z" }
              ],
              "payments": [],
              "disputes": [
                { "id": "d2", "orderId": "o4", "openedById": "c1", "reason": "Late", "status": "Open", "openedAt": "2026-02-20T00:00:00Z" },
                { "id": "d1", "orderId": "o1", "openedById": "c1", "reason": "Quality", "status": "Open", "openedAt": "2026-01-20T00:00:00Z" },
                { "id": "d4", "orderId": "o2", "openedById": "f2", "reason": "Unpaid", "status": "UnderReview", "openedAt": "2026-03-05T00:00:00Z" },
                { "id": "d3", "orderId": "o3", "openedById": "c2", "reason": "Scope", "status": "Open", "openedAt": "2026-02-10T00:00:00Z" }
              ]
            }
          ]
        }
        """;

    /// <summary>
    /// Refund cases. Tenant <c>r</c>: client <c>c1</c> (and <c>c2</c>), freelancer <c>f1</c>.
    /// o-two (Delivered, 30 USD): p-a OnHold 10 USD, p-b Pending 20 USD.
    /// o-released (Disputed, 40 USD): p-released, Released after the refund was proposed.
    /// o-completed (Completed) and o-cancelled (Cancelled), each with a Pending payment.
    /// o-mixed (InProgress, 50 EUR): p-mixed-usd, a Pending USD payment.
    /// Tenant <c>s</c> has an order with the same id o-two for its own client.
    /// </summary>
    public const string Refunds = """
        {
          "tenants": [
            {
              "tenantId": "r",
              "users": [
                { "id": "c1", "displayName": "Client A", "role": "Client", "country": "IE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "c2", "displayName": "Client B", "role": "Client", "country": "IE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "f1", "displayName": "Freelancer A", "role": "Freelancer", "country": "FR", "joinedAt": "2025-01-01T00:00:00Z" }
              ],
              "orders": [
                { "id": "o-two", "clientId": "c1", "freelancerId": "f1", "title": "Two payments", "amount": 30, "currency": "USD", "status": "Delivered", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z", "deliveredAt": "2026-01-19T00:00:00Z" },
                { "id": "o-released", "clientId": "c1", "freelancerId": "f1", "title": "Released", "amount": 40, "currency": "USD", "status": "Disputed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" },
                { "id": "o-completed", "clientId": "c1", "freelancerId": "f1", "title": "Completed", "amount": 5, "currency": "USD", "status": "Completed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" },
                { "id": "o-cancelled", "clientId": "c1", "freelancerId": "f1", "title": "Cancelled", "amount": 6, "currency": "USD", "status": "Cancelled", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" },
                { "id": "o-mixed", "clientId": "c1", "freelancerId": "f1", "title": "Mixed currency", "amount": 50, "currency": "EUR", "status": "InProgress", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" }
              ],
              "payments": [
                { "id": "p-a", "orderId": "o-two", "amount": 10, "currency": "USD", "status": "OnHold", "createdAt": "2026-01-10T00:00:00Z", "holdReason": "Review window", "expectedReleaseAt": "2026-01-25T00:00:00Z" },
                { "id": "p-b", "orderId": "o-two", "amount": 20, "currency": "USD", "status": "Pending", "createdAt": "2026-01-11T00:00:00Z" },
                { "id": "p-released", "orderId": "o-released", "amount": 40, "currency": "USD", "status": "Released", "createdAt": "2026-01-10T00:00:00Z", "releasedAt": "2026-01-21T00:00:00Z" },
                { "id": "p-completed", "orderId": "o-completed", "amount": 5, "currency": "USD", "status": "Pending", "createdAt": "2026-01-10T00:00:00Z" },
                { "id": "p-cancelled", "orderId": "o-cancelled", "amount": 6, "currency": "USD", "status": "Pending", "createdAt": "2026-01-10T00:00:00Z" },
                { "id": "p-mixed-usd", "orderId": "o-mixed", "amount": 50, "currency": "USD", "status": "Pending", "createdAt": "2026-01-10T00:00:00Z" }
              ],
              "disputes": []
            },
            {
              "tenantId": "s",
              "users": [
                { "id": "c1", "displayName": "Client S", "role": "Client", "country": "DE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "f1", "displayName": "Freelancer S", "role": "Freelancer", "country": "DE", "joinedAt": "2025-01-01T00:00:00Z" }
              ],
              "orders": [
                { "id": "o-two", "clientId": "c1", "freelancerId": "f1", "title": "Same id", "amount": 30, "currency": "USD", "status": "Delivered", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" }
              ],
              "payments": [
                { "id": "p-a", "orderId": "o-two", "amount": 10, "currency": "USD", "status": "Pending", "createdAt": "2026-01-10T00:00:00Z" },
                { "id": "p-b", "orderId": "o-two", "amount": 20, "currency": "USD", "status": "Pending", "createdAt": "2026-01-11T00:00:00Z" }
              ],
              "disputes": []
            }
          ]
        }
        """;

    /// <summary>
    /// Clawback dispute records. Tenant <c>k</c>: client <c>c1</c>, freelancer <c>f1</c>; six Disputed orders of 40 USD,
    /// each with one Released payment <c>p-&lt;order&gt;</c>. o-open has the Open dispute d-open, opened by the client;
    /// o-review an UnderReview and o-resolved a Resolved one; o-freelancer has the Open dispute d-freelancer, opened by
    /// the freelancer; o-none and o-elsewhere have none (d-open is on another order). Tenant <c>k2</c> has an order with
    /// the same id o-none and an Open dispute on it.
    /// </summary>
    public const string Clawbacks = """
        {
          "tenants": [
            {
              "tenantId": "k",
              "users": [
                { "id": "c1", "displayName": "Client A", "role": "Client", "country": "IE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "f1", "displayName": "Freelancer A", "role": "Freelancer", "country": "FR", "joinedAt": "2025-01-01T00:00:00Z" }
              ],
              "orders": [
                { "id": "o-open", "clientId": "c1", "freelancerId": "f1", "title": "Open", "amount": 40, "currency": "USD", "status": "Disputed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" },
                { "id": "o-review", "clientId": "c1", "freelancerId": "f1", "title": "Under review", "amount": 40, "currency": "USD", "status": "Disputed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" },
                { "id": "o-resolved", "clientId": "c1", "freelancerId": "f1", "title": "Resolved", "amount": 40, "currency": "USD", "status": "Disputed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" },
                { "id": "o-none", "clientId": "c1", "freelancerId": "f1", "title": "No dispute", "amount": 40, "currency": "USD", "status": "Disputed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" },
                { "id": "o-elsewhere", "clientId": "c1", "freelancerId": "f1", "title": "Dispute elsewhere", "amount": 40, "currency": "USD", "status": "Disputed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" },
                { "id": "o-freelancer", "clientId": "c1", "freelancerId": "f1", "title": "Freelancer's dispute", "amount": 40, "currency": "USD", "status": "Disputed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" }
              ],
              "payments": [
                { "id": "p-o-open", "orderId": "o-open", "amount": 40, "currency": "USD", "status": "Released", "createdAt": "2026-01-10T00:00:00Z", "releasedAt": "2026-01-21T00:00:00Z" },
                { "id": "p-o-review", "orderId": "o-review", "amount": 40, "currency": "USD", "status": "Released", "createdAt": "2026-01-10T00:00:00Z", "releasedAt": "2026-01-21T00:00:00Z" },
                { "id": "p-o-resolved", "orderId": "o-resolved", "amount": 40, "currency": "USD", "status": "Released", "createdAt": "2026-01-10T00:00:00Z", "releasedAt": "2026-01-21T00:00:00Z" },
                { "id": "p-o-none", "orderId": "o-none", "amount": 40, "currency": "USD", "status": "Released", "createdAt": "2026-01-10T00:00:00Z", "releasedAt": "2026-01-21T00:00:00Z" },
                { "id": "p-o-elsewhere", "orderId": "o-elsewhere", "amount": 40, "currency": "USD", "status": "Released", "createdAt": "2026-01-10T00:00:00Z", "releasedAt": "2026-01-21T00:00:00Z" },
                { "id": "p-o-freelancer", "orderId": "o-freelancer", "amount": 40, "currency": "USD", "status": "Released", "createdAt": "2026-01-10T00:00:00Z", "releasedAt": "2026-01-21T00:00:00Z" }
              ],
              "disputes": [
                { "id": "d-open", "orderId": "o-open", "openedById": "c1", "reason": "Not as agreed", "status": "Open", "openedAt": "2026-01-22T00:00:00Z" },
                { "id": "d-review", "orderId": "o-review", "openedById": "c1", "reason": "Not as agreed", "status": "UnderReview", "openedAt": "2026-01-22T00:00:00Z" },
                { "id": "d-resolved", "orderId": "o-resolved", "openedById": "c1", "reason": "Not as agreed", "status": "Resolved", "openedAt": "2026-01-22T00:00:00Z", "resolvedAt": "2026-01-25T00:00:00Z", "resolution": "Kept as delivered." },
                { "id": "d-freelancer", "orderId": "o-freelancer", "openedById": "f1", "reason": "The client will not accept the delivery", "status": "Open", "openedAt": "2026-01-22T00:00:00Z" }
              ]
            },
            {
              "tenantId": "k2",
              "users": [
                { "id": "c1", "displayName": "Client K2", "role": "Client", "country": "DE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "f1", "displayName": "Freelancer K2", "role": "Freelancer", "country": "DE", "joinedAt": "2025-01-01T00:00:00Z" }
              ],
              "orders": [
                { "id": "o-none", "clientId": "c1", "freelancerId": "f1", "title": "Same id", "amount": 40, "currency": "USD", "status": "Disputed", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" }
              ],
              "payments": [
                { "id": "p-o-none", "orderId": "o-none", "amount": 40, "currency": "USD", "status": "Released", "createdAt": "2026-01-10T00:00:00Z", "releasedAt": "2026-01-21T00:00:00Z" }
              ],
              "disputes": [
                { "id": "d-k2", "orderId": "o-none", "openedById": "c1", "reason": "Not as agreed", "status": "Open", "openedAt": "2026-01-22T00:00:00Z" }
              ]
            }
          ]
        }
        """;

    /// <summary>
    /// Multi-payment refunds. Tenant <c>p</c>: client <c>c1</c>, freelancer <c>f1</c>; o-three (Delivered, 60 USD) with
    /// three held payments: p-1 OnHold 10 USD, p-2 OnHold 20 USD and p-3 Pending 30 USD (oldest first).
    /// </summary>
    public const string ThreePayments = """
        {
          "tenants": [
            {
              "tenantId": "p",
              "users": [
                { "id": "c1", "displayName": "Client A", "role": "Client", "country": "IE", "joinedAt": "2025-01-01T00:00:00Z" },
                { "id": "f1", "displayName": "Freelancer A", "role": "Freelancer", "country": "FR", "joinedAt": "2025-01-01T00:00:00Z" }
              ],
              "orders": [
                { "id": "o-three", "clientId": "c1", "freelancerId": "f1", "title": "Three payments", "amount": 60, "currency": "USD", "status": "Delivered", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z", "deliveredAt": "2026-01-19T00:00:00Z" }
              ],
              "payments": [
                { "id": "p-1", "orderId": "o-three", "amount": 10, "currency": "USD", "status": "OnHold", "createdAt": "2026-01-10T00:00:00Z", "holdReason": "Review window", "expectedReleaseAt": "2026-01-25T00:00:00Z" },
                { "id": "p-2", "orderId": "o-three", "amount": 20, "currency": "USD", "status": "OnHold", "createdAt": "2026-01-11T00:00:00Z", "holdReason": "Review window", "expectedReleaseAt": "2026-01-26T00:00:00Z" },
                { "id": "p-3", "orderId": "o-three", "amount": 30, "currency": "USD", "status": "Pending", "createdAt": "2026-01-12T00:00:00Z" }
              ],
              "disputes": []
            }
          ]
        }
        """;
}
