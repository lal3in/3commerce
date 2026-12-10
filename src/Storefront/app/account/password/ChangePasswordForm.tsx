"use client";

import { useActionState } from "react";
import { useTranslations } from "next-intl";
import { changePassword, type PasswordState } from "@/lib/auth-actions";

interface ChangePasswordFormProps {
  /** After an operator reset: the "current" password is the temporary one. */
  forced: boolean;
}

const ERROR_KEYS = { mismatch: "passwordMismatch", rejected: "passwordRejected", failed: "passwordChangeFailed" } as const;

// Client leaf: form state only; the gateway call stays in the server action (components.md §2).
export function ChangePasswordForm({ forced }: ChangePasswordFormProps) {
  const t = useTranslations("auth");
  const [state, formAction, pending] = useActionState<PasswordState, FormData>(changePassword, {});
  const errorKey = state.error ? ERROR_KEYS[state.error as keyof typeof ERROR_KEYS] ?? "passwordChangeFailed" : null;

  const field = (name: "currentPassword" | "newPassword" | "confirmPassword", label: string, autoComplete: string, min?: number) => (
    <div>
      <label htmlFor={name} className="block text-sm font-medium" title={t(`tips.${name}`)}>
        {label}
      </label>
      <input
        id={name}
        name={name}
        type="password"
        required
        minLength={min}
        maxLength={256}
        autoComplete={autoComplete}
        title={t(`tips.${name}`)}
        aria-describedby={`${name}-tip`}
        className="mt-1 w-full rounded-md border border-neutral-300 px-3 py-2 text-sm"
      />
      <span id={`${name}-tip`} className="sr-only">{t(`tips.${name}`)}</span>
    </div>
  );

  return (
    <form action={formAction} className="space-y-3">
      {errorKey && (
        <p role="alert" className="rounded bg-red-50 text-red-700 px-3 py-2 text-sm">
          {t(errorKey)}
        </p>
      )}
      {field("currentPassword", forced ? t("currentPasswordTemporary") : t("currentPassword"), "current-password")}
      {field("newPassword", t("newPassword"), "new-password", 10)}
      {field("confirmPassword", t("confirmPassword"), "new-password", 10)}
      <button
        type="submit"
        disabled={pending}
        title={t("tips.changePassword")}
        className="w-full rounded-md bg-neutral-900 text-white py-2 text-sm font-medium disabled:opacity-50"
      >
        {pending ? t("changingPassword") : t("changePassword")}
      </button>
    </form>
  );
}
