import { DashboardOverview, useT } from "@seliseblocks/genesis-os";
import { PageHeader } from "@/components/page-header/page-header";

export function ReleaseDashboardOverview() {
  const { t } = useT("release.shared");
  return (
    <>
      <PageHeader
        title={t("NAVIGATION_MENUS.OVERVIEW")}
        description={t("NAVIGATION_MENUS.OVERVIEW_DESCRIPTION")}
      />
      <div className="[&>main]:p-0">
        <DashboardOverview />
      </div>
    </>
  );
}
