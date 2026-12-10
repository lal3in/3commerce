import { cookies } from "next/headers";
import { redirect } from "next/navigation";
import { getTranslations } from "next-intl/server";
import { ChangePasswordForm } from "./ChangePasswordForm";

export const metadata = { title: "Change password" };

// The forced change after an operator reset (?required=1 — that session holds no claims yet, so this page needs only
// the cookie, not a profile) and the member's own password change (ADR-0084). Dynamic: reads the session cookie.
export default async function ChangePasswordPage({ searchParams }: { searchParams: Promise<{ required?: string }> }) {
  const [t, { required }] = await Promise.all([getTranslations("auth"), searchParams]);
  if (!(await cookies()).has("3c_session")) {
    redirect("/login");
  }

  const forced = required === "1";
  return (
    <div className="max-w-sm mx-auto">
      <h1 className="text-xl font-semibold mb-4">{t("changePasswordTitle")}</h1>
      <p className="mb-4 text-sm text-neutral-600">{forced ? t("changePasswordRequired") : t("changePasswordIntro")}</p>
      <ChangePasswordForm forced={forced} />
    </div>
  );
}
