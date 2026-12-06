import {
  Form,
  FormControl,
  FormField,
  FormItem,
  FormLabel,
  FormMessage,
} from "@/components/ui-kits/form/form";
import { useForm } from "react-hook-form";
import { zodResolver } from "@hookform/resolvers/zod";
import { Input } from "@/components/ui-kits/input/input";
import { Link } from "react-router";
import { Button } from "@/components/ui-kits/button/button";
import { useAuthStore } from "@/store/auth.store";
import { showErrorToast } from "@/hooks/use-toast";
import { useNavigate } from "react-router";
import { useState } from "react";
import { useT } from "@seliseblocks/genesis-os";
import {
  signinFormDefaultValue,
  createSigninFormSchema,
  type SigninFormValues,
} from "./schema";
import { useOIDCContext } from "@/layouts/oidc-layout/oidc-layout";
import {
  ISigninByEmailPayload,
  ISigninByEmailResponse,
} from "@blocks-idp/authentication/models/auth.model";
import {
  buildOIDCNavigationUrl,
  getCurrentOIDCParams,
} from "@blocks-idp/authentication/utils/oidc.util";
import { PasswordInput } from "@/components/password-input";
import { getRuntimeEnv } from "@/lib/runtime-env";

export const signinByEmail = async (
  payload: ISigninByEmailPayload & { projectKey: string },
): Promise<ISigninByEmailResponse> => {
  try {
    // Login is issued by the IDP, not the deployment API.
    const url = `${getRuntimeEnv("BLOCKS_IDP_BASE_URL")}/api/Authentication/Login`;

    const headers: Record<string, string> = {
      "Content-Type": "application/json",
      accept: "*/*",
    };

    if (payload.projectKey) {
      headers["X-Blocks-Key"] = payload.projectKey;
    }

    const body = JSON.stringify({
      username: payload.username,
      password: payload.password,
      clientId: payload.clientId,
      redirectUri: payload.redirectUri,
      scope: payload.scope,
      state: payload.state,
      nonce: "",
    });

    const response = await fetch(url, {
      method: "POST",
      headers,
      body,
      credentials: "include",
      referrerPolicy: "no-referrer",
    });

    if (!response.ok) {
      const errorText = await response.text();
      let errorJSON: { error?: string; error_description?: string } | null =
        null;
      try {
        errorJSON = JSON.parse(errorText);
      } catch {
        // not JSON
      }
      if (errorJSON?.error) {
        throw errorJSON;
      }
      throw new Error(`HTTP ${response.status}: ${response.statusText}`);
    }

    const text = await response.text();

    if (!text || text.trim() === "") {
      console.error("Empty response from signin API, continuing with flow");
      return { access_token: "authenticated" } as ISigninByEmailResponse;
    }

    const parsed = JSON.parse(text);
    return parsed;
  } catch (error) {
    console.error("[Signin By Email] Error:", error);
    throw error;
  }
};

const withErrorQuery = (baseUrl: string, apiError: { error?: string; error_description?: string } | undefined) => {
  const errorParams = new URLSearchParams();
  if (apiError?.error) errorParams.set("error", apiError.error);
  if (apiError?.error_description) errorParams.set("error_description", apiError.error_description);
  const errorQuery = errorParams.toString();
  if (!errorQuery) return baseUrl;
  const separator = baseUrl.includes("?") ? "&" : "?";
  return `${baseUrl}${separator}${errorQuery}`;
};

export const OidcSigninForm = () => {
  const { themeColor, projectKey, clientId, scope, state, redirectUri, nonce } =
    useOIDCContext();
  const navigate = useNavigate();
  const { setAuthenticated } = useAuthStore();
  const [isPending, setIsPending] = useState(false);
  const { t } = useT("release.idp");

  const form = useForm<SigninFormValues>({
    defaultValues: signinFormDefaultValue,
    resolver: (values, context, options) =>
      zodResolver(createSigninFormSchema(t))(values, context, options),
  });

  const onSubmitHandler = async (values: SigninFormValues) => {
    try {
      if (!projectKey) {
        showErrorToast({ errors: t("OIDC_SIGNIN_FORM.PROJECT_KEY_REQUIRED") });
        return;
      }

      setIsPending(true);
      const res = await signinByEmail({
        username: values.username,
        password: values.password,
        projectKey,
        ...(clientId && { clientId }),
        ...(scope && { scope }),
        ...(state && { state }),
        ...(redirectUri && { redirectUri }),
        ...(nonce && { nonce }),
      });

      if (res.enable_mfa) {
        void navigate(
          buildOIDCNavigationUrl(
            `/mfa-check?mfa_id=${res.mfaId}&mfa_type=${res.mfaType}`,
          ),
        );
        return;
      }

      try {
        localStorage.setItem("oidc-auth-storage", JSON.stringify(res));
      } catch (e) {
        console.error("Failed to save token response to localStorage", e);
      }

      setAuthenticated();

      const params = getCurrentOIDCParams();
      // Add userName from the form to the params
      params.set("userName", values.username);

      const permissionUrl = `/oidc/permission?${params.toString()}`;
      navigate(permissionUrl);
    } catch (_error: unknown) {
      const apiError = _error as { error?: string; error_description?: string };
      const baseUrl = buildOIDCNavigationUrl(`/oidc/error`);
      void navigate(withErrorQuery(baseUrl, apiError));
    } finally {
      setIsPending(false);
    }
  };

  return (
    <Form {...form}>
      <form
        onSubmit={form.handleSubmit(onSubmitHandler)}
        className="flex flex-col gap-4">
        <FormField
          control={form.control}
          name="username"
          render={({ field }) => (
            <FormItem>
              <FormLabel>{t("common:EMAIL")}</FormLabel>
              <FormControl>
                <Input placeholder={t("OIDC_SIGNIN_FORM.EMAIL_PLACEHOLDER")} {...field} />
              </FormControl>
              <FormMessage />
            </FormItem>
          )}
        />
        <FormField
          control={form.control}
          name="password"
          render={({ field }) => (
            <FormItem>
              <FormLabel>{t("OIDC_SIGNIN_FORM.PASSWORD")}</FormLabel>
              <FormControl>
                <PasswordInput placeholder={t("OIDC_SIGNIN_FORM.PASSWORD_PLACEHOLDER")} {...field} />
              </FormControl>
              <FormMessage />
            </FormItem>
          )}
        />

        <Link
          to={buildOIDCNavigationUrl("/oidc/forgot-password")}
          className="ml-auto inline-block text-sm hover:underline"
          style={{ color: themeColor }}>
          {t("OIDC_SIGNIN_FORM.FORGOT_PASSWORD")}
        </Link>

        <Button
          type="submit"
          className="w-full rounded hover:opacity-90"
          style={{
            backgroundColor: themeColor,
          }}
          disabled={isPending}>
          {t("OIDC_SIGNIN_FORM.LOG_IN")}
        </Button>
      </form>
    </Form>
  );
};
