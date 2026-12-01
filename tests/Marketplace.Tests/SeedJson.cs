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
}
