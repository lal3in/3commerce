"use client";

import { useActionState, useEffect } from "react";
import { useRouter } from "next/navigation";
import { useTranslations } from "next-intl";
import { unlockStorefront, type UnlockState } from "@/lib/storefront-access-actions";

interface StorefrontPasswordGateProps {
  storefrontId: string;
  name: string;
}

/**
 * The password page of a password-protected storefront (ADR-0083). Nothing of the store renders until the shopper enters
 * its password; on success the server action stores the access token in an HttpOnly cookie and the page re-renders as
 * the store.
 */
export function StorefrontPasswordGate({ storefrontId, name }: StorefrontPasswordGateProps) {
  const t = useTranslations("storefrontAccess");
  const router = useRouter();
  const [state, action, pending] = useActionState<UnlockState, FormData>(unlockStorefront, {});

  useEffect(() => {
    if (state.ok) router.refresh();
  }, [state.ok, router]);

  return (
    <section className="mx-auto max-w-md py-12" aria-labelledby="storefront-password-title" data-testid="storefront-password-gate">
      <h1 id="storefront-password-title" className="text-2xl font-semibold">
        {t("title")}
      </h1>
      <p className="mt-2 text-sm text-neutral-600">{t("intro", { name })}</p>
      <form action={action} className="mt-6 space-y-3">
        <input type="hidden" name="storefrontId" value={storefrontId} />
        <label htmlFor="storefront-password" className="block text-sm font-medium">
          {t("label")}
        </label>
        <input
          id="storefront-password"
          name="password"
          type="password"
          required
          autoComplete="current-password"
          title={t("tips.password")}
          aria-describedby={state.error ? "storefront-password-error" : undefined}
          aria-invalid={state.error ? true : undefined}
          className="w-full rounded-md border border-neutral-300 px-3 py-2 text-sm focus:outline-none focus:ring-2 focus:ring-neutral-400"
        />
        {state.error && (
          <p id="storefront-password-error" role="alert" className="text-sm text-red-700">
            {t(`errors.${state.error}`)}
          </p>
        )}
        <button
          type="submit"
          disabled={pending}
          className="rounded-md bg-neutral-900 px-4 py-2 text-sm font-medium text-white disabled:opacity-60"
        >
          {pending ? t("submitting") : t("submit")}
        </button>
      </form>
    </section>
  );
}
