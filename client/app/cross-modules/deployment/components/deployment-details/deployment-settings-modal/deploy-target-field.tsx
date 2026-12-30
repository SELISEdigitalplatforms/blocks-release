import { RadioGroup, RadioGroupItem } from "@/components/ui-kits/radio-group/radio-group";
import type {
  DeployTarget,
  IDeployTargetInfo,
} from "@blocks-deployment/models/github-info";
import { DEPLOY_TARGET_OPTIONS } from "@blocks-deployment/models/deployment-settings";
import { useT } from "@seliseblocks/genesis-os";

type DeployTargetFieldProps = Readonly<{
  info: IDeployTargetInfo;
  /** False shows the choice as text. */
  canChoose: boolean;
  selected: DeployTarget;
  onSelect: (target: DeployTarget) => void;
}>;

/** Static site or container: a choice while deploying until the first success, plain text everywhere else. */
export function DeployTargetField({
  info,
  canChoose,
  selected,
  onSelect,
}: DeployTargetFieldProps) {
  const { t } = useT("release.deployment.details");
  const hints: Record<DeployTarget, string> = {
    blob: t("DEPLOYMENT_SETTINGS_MODAL.TARGET_STATIC_HINT"),
    k8s: t("DEPLOYMENT_SETTINGS_MODAL.TARGET_CONTAINER_HINT"),
  };
  const shownHint = info.isLocked
    ? t("DEPLOYMENT_SETTINGS_MODAL.TARGET_LOCKED_HINT")
    : t("DEPLOYMENT_SETTINGS_MODAL.TARGET_OPEN_HINT");

  return (
    <div className="w-full">
      <p id="deploy-target-heading" className="mb-3 block text-sm font-medium">
        {t("DEPLOYMENT_SETTINGS_MODAL.TARGET")}
      </p>
      {canChoose ? (
        <RadioGroup
          aria-labelledby="deploy-target-heading"
          value={selected}
          onValueChange={(value) => onSelect(value as DeployTarget)}
          className="grid grid-cols-1 gap-4 md:grid-cols-2">
          {DEPLOY_TARGET_OPTIONS.map((option) => (
            <div key={option.value} className="flex items-start space-x-2">
              <RadioGroupItem
                value={option.value}
                id={`deploy-target-${option.value}`}
                aria-describedby={`deploy-target-${option.value}-hint`}
                checked={selected === option.value}
              />
              <div>
                <label
                  htmlFor={`deploy-target-${option.value}`}
                  className="text-sm">
                  {option.label}
                </label>
                <p
                  id={`deploy-target-${option.value}-hint`}
                  className="text-xs text-low-emphasis">
                  {hints[option.value]}
                </p>
              </div>
            </div>
          ))}
        </RadioGroup>
      ) : (
        <p className="text-sm">
          {
            DEPLOY_TARGET_OPTIONS.find((option) => option.value === info.target)
              ?.label
          }
        </p>
      )}
      <p className="mt-2 text-xs text-low-emphasis">
        {canChoose
          ? t("DEPLOYMENT_SETTINGS_MODAL.TARGET_CHOOSE_HINT")
          : shownHint}
      </p>
    </div>
  );
}
