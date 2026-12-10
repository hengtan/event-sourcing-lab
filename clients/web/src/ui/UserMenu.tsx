import * as RadixMenu from "@radix-ui/react-dropdown-menu";
import { Check, ChevronRight, ChevronsUpDown, Languages, LogOut } from "lucide-react";
import { locales, setLocale, t, useLocale } from "../lib/i18n";
import { setTheme, themes, useTheme, type Theme } from "../lib/theme";
import { Segmented } from "./Segmented";

const themeLabel = (theme: Theme): string => t(`theme.${theme}`);

interface Props {
  email: string;
  onSignOut: () => void;
}

export function UserMenu({ email, onSignOut }: Props) {
  const theme = useTheme();
  const locale = useLocale();
  const initials = email.slice(0, 2).toUpperCase();
  const current = locales.find((l) => l.value === locale);
  return (
    <RadixMenu.Root>
      <RadixMenu.Trigger asChild>
        <button className="me-btn" type="button" aria-label={t("menu.user", { email })}>
          <span className="avatar" aria-hidden="true" data-initials={initials} />
          <span className="me-who">{email}</span>
          <ChevronsUpDown size={16} aria-hidden="true" />
        </button>
      </RadixMenu.Trigger>
      <RadixMenu.Portal>
        <RadixMenu.Content className="menu user-menu" side="top" align="start" sideOffset={8}>
          <div className="menu-head">
            <span className="avatar" aria-hidden="true" data-initials={initials} />
            <span className="menu-email">{email}</span>
          </div>
          <div className="menu-theme">
            <Segmented
              fill
              label={t("theme.label")}
              options={themes.map((value) => ({ value, label: themeLabel(value) }))}
              value={theme}
              onChange={setTheme}
            />
          </div>
          <RadixMenu.Sub>
            <RadixMenu.SubTrigger className="menu-item">
              <Languages size={16} aria-hidden="true" />
              {t("nav.language")}
              <span className="menu-end">{current?.value === "pt-BR" ? "Português" : "English"}<ChevronRight size={14} aria-hidden="true" /></span>
            </RadixMenu.SubTrigger>
            <RadixMenu.Portal>
              <RadixMenu.SubContent className="menu" sideOffset={8}>
                <RadixMenu.RadioGroup value={locale} onValueChange={(v) => setLocale(v === "en" ? "en" : "pt-BR")}>
                  {locales.map((l) => (
                    <RadixMenu.RadioItem key={l.value} value={l.value} className="menu-item menu-radio">
                      {l.value === "pt-BR" ? "Português" : "English"}
                      <RadixMenu.ItemIndicator className="menu-check"><Check size={14} aria-hidden="true" /></RadixMenu.ItemIndicator>
                    </RadixMenu.RadioItem>
                  ))}
                </RadixMenu.RadioGroup>
              </RadixMenu.SubContent>
            </RadixMenu.Portal>
          </RadixMenu.Sub>
          <RadixMenu.Item className="menu-item" onSelect={onSignOut}>
            <LogOut size={16} aria-hidden="true" />
            {t("nav.signOut")}
          </RadixMenu.Item>
        </RadixMenu.Content>
      </RadixMenu.Portal>
    </RadixMenu.Root>
  );
}
