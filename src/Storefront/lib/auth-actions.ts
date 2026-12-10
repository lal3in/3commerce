"use server";

import { cookies } from "next/headers";
import { redirect } from "next/navigation";
import { privateCookie } from "./cookie-options";
import { clientIpHeaders, GATEWAY_URL } from "./gateway";

export type AuthState = { error?: string; mfaRequired?: boolean };

// Mutations go through Server Actions so cookies/internal URLs never reach the client
// (components.md §2). On login we forward the gateway's Set-Cookie to the browser.
export async function login(_prev: AuthState, formData: FormData): Promise<AuthState> {
  const email = String(formData.get("email") ?? "");
  const password = String(formData.get("password") ?? "");
  const mfaCode = String(formData.get("mfaCode") ?? "").trim();

  // The shopper's own address, signed (ADR-0081): the gateway's auth window is per shopper + per account, not one
  // window for everyone signing in through this server.
  const clientIp = await clientIpHeaders();
  const response = await fetch(`${GATEWAY_URL}/api/identity/login`, {
    method: "POST",
    headers: { "content-type": "application/json", ...clientIp },
    body: JSON.stringify({ email, password }),
  });

  if (!response.ok) {
    return { error: "Invalid email or password." };
  }

  // MFA-enrolled account: the session is pending until /mfa/challenge passes; a pending
  // session carries no claims anywhere, so completing it here is the only option.
  const body = (await response.json().catch(() => null)) as { mfaRequired?: boolean; passwordChangeRequired?: boolean } | null;
  if (body?.mfaRequired) {
    const token = response.headers.get("set-cookie")?.match(/3c_session=([^;]+)/)?.[1];
    if (!mfaCode || !token) {
      return { mfaRequired: true, error: "Enter the 6-digit code from your authenticator app." };
    }

    const challenge = await fetch(`${GATEWAY_URL}/api/identity/mfa/challenge`, {
      method: "POST",
      headers: { "content-type": "application/json", cookie: `3c_session=${token}`, ...clientIp },
      body: JSON.stringify({ code: mfaCode }),
    });
    if (!challenge.ok) {
      return { mfaRequired: true, error: "That code was not accepted — try the current one." };
    }
  }

  await forwardSessionCookie(response);
  // Operator-reset password (audit F-O): the session holds no claims until a new password is chosen.
  if (body?.passwordChangeRequired) {
    redirect("/account/password?required=1");
  }
  redirect("/account");
}

export type PasswordState = { error?: string };

// PUT /api/identity/password with the session cookie (ADR-0084): the forced change after an operator reset, and the
// member's own "change password". Identity re-checks the current password and signs every other session out.
export async function changePassword(_prev: PasswordState, formData: FormData): Promise<PasswordState> {
  const currentPassword = String(formData.get("currentPassword") ?? "");
  const newPassword = String(formData.get("newPassword") ?? "");
  if (newPassword !== String(formData.get("confirmPassword") ?? "")) {
    return { error: "mismatch" };
  }

  const session = (await cookies()).get("3c_session");
  if (!session) {
    redirect("/login");
  }

  const response = await fetch(`${GATEWAY_URL}/api/identity/password`, {
    method: "PUT",
    headers: { "content-type": "application/json", cookie: `3c_session=${session.value}`, ...(await clientIpHeaders()) },
    body: JSON.stringify({ currentPassword, newPassword }),
  });
  if (response.status === 401) {
    redirect("/login");
  }
  if (response.status === 400) {
    return { error: "rejected" };
  }
  if (!response.ok) {
    return { error: "failed" };
  }

  redirect("/account");
}

function optional(formData: FormData, key: string): string | null {
  const v = String(formData.get(key) ?? "").trim();
  return v.length > 0 ? v : null;
}

export async function register(_prev: AuthState, formData: FormData): Promise<AuthState> {
  const email = String(formData.get("email") ?? "");
  const password = String(formData.get("password") ?? "");
  const firstName = String(formData.get("firstName") ?? "").trim();
  const lastName = String(formData.get("lastName") ?? "").trim();
  const phone = String(formData.get("phone") ?? "").trim();
  const dateOfBirth = String(formData.get("dateOfBirth") ?? "").trim();

  // First/Last name, phone and DOB are required for a member account (recurrent-payment services).
  if (!firstName || !lastName || !phone || !dateOfBirth) {
    return { error: "First name, last name, phone and date of birth are required." };
  }

  const response = await fetch(`${GATEWAY_URL}/api/identity/register`, {
    method: "POST",
    headers: { "content-type": "application/json", ...(await clientIpHeaders()) },
    body: JSON.stringify({
      email,
      password,
      title: optional(formData, "title"),
      firstName,
      middleName: optional(formData, "middleName"),
      lastName,
      preferredName: optional(formData, "preferredName"),
      phone,
      dateOfBirth,
      marketingConsent: formData.get("marketingConsent") === "on",
    }),
  });

  if (!response.ok) {
    return { error: "Could not register. Try a different email or a longer password." };
  }

  redirect("/login?registered=1");
}

export async function logout(): Promise<void> {
  const cookieStore = await cookies();
  const session = cookieStore.get("3c_session");
  if (session) {
    await fetch(`${GATEWAY_URL}/api/identity/logout`, {
      method: "POST",
      headers: { cookie: `3c_session=${session.value}`, ...(await clientIpHeaders()) },
    });
    cookieStore.delete("3c_session");
  }
  redirect("/");
}

async function forwardSessionCookie(response: Response): Promise<void> {
  const setCookie = response.headers.get("set-cookie");
  const match = setCookie?.match(/3c_session=([^;]+)/);
  if (match) {
    const cookieStore = await cookies();
    // The cookie the browser actually holds (login is a server action): Secure in production (audit F-G, ADR-0082).
    cookieStore.set("3c_session", match[1], privateCookie());
  }
}
