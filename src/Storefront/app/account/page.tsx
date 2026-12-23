import Link from "next/link";
import { redirect } from "next/navigation";
import { getTranslations } from "next-intl/server";
import { getAddresses, getProfile, getMyOrders, getMySubscriptions, getMyUsageCharges, getSavedPaymentMethods } from "@/lib/gateway";
import { formatMoney } from "@/lib/money";
import { LocalTime } from "@/components/LocalTime";
import { logout } from "@/lib/auth-actions";
import { AddressForms } from "@/components/account/AccountForms";
import { BusinessIdentityForm } from "@/components/account/BusinessIdentityForm";
import { CardEntryForm } from "@/components/account/CardEntryForm";
import { CardBillingAddressForm } from "@/components/account/CardBillingAddressForm";
import { OrderHistory } from "@/components/account/OrderHistory";
import { MeterKeys, UsageChargeKind } from "@/lib/usage-charge-pay";

export const metadata = { title: "Account" };

// Dynamic, cookie-dependent page — never cached (components.md §1 rendering table).
export default async function AccountPage({ searchParams }: { searchParams: Promise<{ address?: string; card?: string; orders?: string }> }) {
  const [t, tc, ts, tu] = await Promise.all([
    getTranslations("account"), getTranslations("common"), getTranslations("subscriptions"), getTranslations("usageCharges"),
  ]);
  const profile = await getProfile();
  if (!profile) {
    redirect("/login");
  }
  const status = await searchParams;
  // Order history is keyset-paged and the page is URL state (components.md §4): ?orders=<cursor> is an older page.
  const [{ orders, nextCursor }, addresses, paymentMethods, subscriptions, usageCharges] = await Promise.all([
    getMyOrders(status.orders), getAddresses(), getSavedPaymentMethods(), getMySubscriptions(), getMyUsageCharges(),
  ]);
  const statusKey = (s: string) => (["Active", "Trialing", "PastDue", "Cancelled"] as const).find((k) => k === s) ?? "Active";

  return (
    <div className="max-w-2xl">
      <h1 className="text-xl font-semibold mb-4">{t("title")}</h1>
      <dl className="space-y-2 text-sm">
        <div className="flex justify-between border-b border-neutral-100 py-2">
          <dt className="text-neutral-500">{t("email")}</dt>
          <dd>{profile.email}</dd>
        </div>
        <div className="flex justify-between border-b border-neutral-100 py-2">
          <dt className="text-neutral-500">{t("name")}</dt>
          <dd>{[profile.title, profile.firstName, profile.middleName, profile.lastName].filter(Boolean).join(" ") || tc("notSet")}</dd>
        </div>
        {profile.preferredName && (
          <div className="flex justify-between border-b border-neutral-100 py-2">
            <dt className="text-neutral-500">{t("preferredName")}</dt>
            <dd>{profile.preferredName}</dd>
          </div>
        )}
        <div className="flex justify-between border-b border-neutral-100 py-2">
          <dt className="text-neutral-500">{t("phone")}</dt>
          <dd>{profile.phone || tc("notSet")}</dd>
        </div>
        <div className="flex justify-between border-b border-neutral-100 py-2">
          <dt className="text-neutral-500">{t("dateOfBirth")}</dt>
          <dd>{profile.dateOfBirth || tc("notSet")}</dd>
        </div>
        <div className="flex justify-between border-b border-neutral-100 py-2">
          <dt className="text-neutral-500">{t("emailVerified")}</dt>
          <dd>{profile.emailVerified ? tc("yes") : tc("pending")}</dd>
        </div>
      </dl>

      {/* ADR-0063 P3b: the default business identity that prefills checkout's Business purchase block. */}
      <h2 className="mt-8 text-lg font-semibold">{t("businessIdentity.heading")}</h2>
      <BusinessIdentityForm identity={profile.businessIdentity ?? null} />

      <h2 className="mt-8 text-lg font-semibold">{t("addressBook")}</h2>
      <AddressForms addresses={addresses} addressStatus={status.address} />

      <h2 className="mt-8 text-lg font-semibold">{t("savedCards")}</h2>
      {paymentMethods.length === 0 ? (
        <p className="mt-2 text-sm text-neutral-500">{t("noSavedCards")}</p>
      ) : (
        <ul className="mt-2 divide-y divide-neutral-100 text-sm">
          {paymentMethods.map((method) => (
            <li key={method.id} className="flex flex-wrap items-center justify-between gap-3 py-2" data-testid="saved-card">
              <div>
                <span>{t("cardSummary", { brand: method.brand.toUpperCase(), last4: method.last4 })}</span>
                <span className="ml-2 text-neutral-500">
                  {t(method.isDefault ? "cardExpiryDefault" : "cardExpiry", { expMonth: method.expMonth, expYear: method.expYear })}
                </span>
              </div>
              <div className="flex gap-2">
                {!method.isDefault && (
                  <form action={`/account/payment-method/${method.id}`} method="post">
                    <button
                      type="submit"
                      name="action"
                      value="make-default"
                      title={t("tips.makeDefaultCardAction")}
                      className="rounded-md border border-neutral-300 px-3 py-1 text-xs"
                    >
                      {t("makeDefault")}
                    </button>
                  </form>
                )}
                {!method.isDefault && (
                  <form action={`/account/payment-method/${method.id}`} method="post">
                    <button
                      type="submit"
                      name="action"
                      value="delete"
                      title={t("tips.deleteCard")}
                      className="rounded-md border border-red-300 px-3 py-1 text-xs text-red-700"
                    >
                      {t("delete")}
                    </button>
                  </form>
                )}
              </div>
              {/* mem_2: this card's own billing address — checkout's bill-to prefill when paying with it. */}
              <CardBillingAddressForm methodId={method.id} address={method.billingAddress ?? null} />
            </li>
          ))}
        </ul>
      )}
      <CardEntryForm email={profile.email} cardStatus={status.card} />

      <h2 className="mt-8 text-lg font-semibold">{t("orderHistory")}</h2>
      {/* FR-7: guest orders only attach to a VERIFIED email — be honest while it's pending. */}
      {!profile.emailVerified && (
        <p className="mt-2 rounded-md border border-amber-200 bg-amber-50 px-3 py-2 text-sm text-amber-800">
          {t("verifyEmailNotice", { email: profile.email })}
        </p>
      )}
      {orders.length === 0 ? (
        !profile.emailVerified ? null : <p className="mt-2 text-sm text-neutral-500">{t("noOrders")}</p>
      ) : (
        <OrderHistory orders={orders} />
      )}
      {(status.orders || nextCursor) && (
        <nav aria-label={t("ordersPaging")} className="mt-2 flex gap-4 text-sm" data-testid="orders-paging">
          {status.orders && (
            <Link href="/account" className="underline text-neutral-500" data-testid="orders-newest">
              {t("newestOrders")}
            </Link>
          )}
          {nextCursor && (
            <Link href={`/account?orders=${encodeURIComponent(nextCursor)}`} className="underline text-neutral-500" data-testid="orders-older">
              {t("olderOrders")}
            </Link>
          )}
        </nav>
      )}

      {/* Subscriptions (ADR-0057 amendment 2026-10-27): a past-due one links its "complete payment" page. */}
      <h2 className="mt-8 text-lg font-semibold">{ts("heading")}</h2>
      {subscriptions.length === 0 ? (
        <p className="mt-2 text-sm text-neutral-500">{ts("none")}</p>
      ) : (
        <ul className="mt-2 divide-y divide-neutral-100 text-sm" data-testid="account-subscriptions">
          {subscriptions.map((s) => (
            <li key={s.id} className="flex flex-wrap items-center justify-between gap-3 py-2">
              <div>
                <span>{formatMoney(s.priceMinor, s.currency)}</span>
                <span className={s.status === "PastDue" ? "ml-2 font-medium text-amber-700" : "ml-2 text-neutral-500"}>
                  {ts(`status.${statusKey(s.status)}`)}
                </span>
                {s.status !== "Cancelled" && (
                  <span className="ml-2 text-neutral-500">
                    {ts.rich("renewsOn", { date: () => <LocalTime iso={s.currentPeriodEnd} dateOnly /> })}
                  </span>
                )}
              </div>
              {s.status === "PastDue" && (
                <Link
                  href={`/account/subscriptions/${s.id}/pay`}
                  title={ts("tips.completePayment")}
                  className="rounded-md bg-neutral-900 px-3 py-1 text-xs font-medium text-white"
                >
                  {ts("completePaymentLink")}
                </Link>
              )}
            </li>
          ))}
        </ul>
      )}

      {/* Unpaid usage charges (usage_charge_pay_page): shown only when one is owed, each linking its "complete payment" page. */}
      {usageCharges.length > 0 && (
        <>
          <h2 className="mt-8 text-lg font-semibold">{tu("heading")}</h2>
          <ul className="mt-2 divide-y divide-neutral-100 text-sm" data-testid="account-usage-charges">
            {usageCharges.map((c) => {
              const meter = tu(`meter.${MeterKeys[c.meter] ?? "Token"}`);
              return (
                <li key={c.reference} className="flex flex-wrap items-center justify-between gap-3 py-2">
                  <div>
                    <span>{tu(c.kind === UsageChargeKind.AutoLoad ? "kind.AutoLoad" : "kind.Overage", { meter })}</span>
                    <span className="ml-2">{formatMoney(c.amountDueMinor ?? c.priceMinor, c.currency)}</span>
                    <span className={c.status === "Abandoned" ? "ml-2 font-medium text-red-700" : "ml-2 font-medium text-amber-700"}>
                      {tu(c.status === "Abandoned" ? "status.Abandoned" : "status.PastDue")}
                    </span>
                  </div>
                  <Link
                    href={`/account/usage-charges/${encodeURIComponent(c.reference)}/pay`}
                    title={tu("tips.completePayment")}
                    className="rounded-md bg-neutral-900 px-3 py-1 text-xs font-medium text-white"
                  >
                    {tu("completePaymentLink")}
                  </Link>
                </li>
              );
            })}
          </ul>
        </>
      )}

      <h2 className="mt-8 text-lg font-semibold">{t("myAccess")}</h2>
      <p className="mt-2 text-sm">
        <Link href="/account/access" className="text-neutral-700 underline underline-offset-2">{t("myAccessLink")}</Link>
      </p>

      <p className="mt-6 text-sm">
        <Link href="/account/password" title={t("tips.changePassword")} className="text-neutral-700 underline underline-offset-2">
          {t("changePassword")}
        </Link>
      </p>

      <form action={logout} className="mt-6">
        <button type="submit" title={t("tips.logOut")} className="rounded-md border border-neutral-300 px-4 py-2 text-sm">
          {t("logOut")}
        </button>
      </form>
    </div>
  );
}
