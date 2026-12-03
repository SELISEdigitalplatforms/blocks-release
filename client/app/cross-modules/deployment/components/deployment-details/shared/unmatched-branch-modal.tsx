import { Loader, X } from "lucide-react";
import { useT } from "@seliseblocks/genesis-os";
import { useState, useEffect, useRef } from "react";
import { toast } from "@/hooks/use-toast";
import { IRepoResponse } from "@blocks-deployment/components/deployment-home/repo-cards/repo-cards";
import { Button } from "@/components/ui-kits/button/button";
import type { QueryObserverResult } from "@tanstack/react-query";
import type { IBranchMatchResponse } from "@blocks-deployment/models/github-info";

type ModalState = "loading" | "error" | "success";

interface BranchVerificationModalProps {
  isOpen: boolean;
  onClose: () => void;
  onSuccess: () => void;
  onApiComplete: () => void;
  onRetry: () => void;
  onReopenModal: () => void;
  onForceShowSuccess: () => void;
  repo: IRepoResponse;
  refetch: () => Promise<QueryObserverResult<IBranchMatchResponse>>;
  isProcessing: boolean;
  skipInitialVerification?: boolean;
}

export default function BranchVerificationModal({
  isOpen,
  onClose,
  onSuccess,
  repo,
  refetch,
  isProcessing,
  skipInitialVerification = false,
  onApiComplete,
  onReopenModal,
  onRetry,
}: BranchVerificationModalProps) {
  const { t } = useT("release.deployment.details");
  const [modalState, setModalState] = useState<ModalState>("loading");
  const [isRetrying, setIsRetrying] = useState(false);
  const isCancelledRef = useRef(false);
  const isRetryingRef = useRef(false);

  const handleBranchVerification = async () => {
    try {
      const result = await refetch();

      onApiComplete();

      setIsRetrying(false);
      isRetryingRef.current = false;

      if (isCancelledRef.current) {
        if (result.error || !result.data?.isSuccess) {
          setTimeout(() => {
            onReopenModal();
          }, 100);
        }
        return;
      }

      if (result.error) {
        setModalState("error");
        toast({
          title: t("UNMATCHED_BRANCH_MODAL.TOAST_TITLE"),
          description: t("UNMATCHED_BRANCH_MODAL.TOAST_DESCRIPTION"),
          variant: "destructive",
        });
        return;
      }

      if (result.data?.isSuccess) {
        setModalState("success");
        setTimeout(() => {
          if (!isCancelledRef.current) {
            onSuccess();
          }
        }, 800);
      } else {
        setModalState("error");
      }
    } catch {
      onApiComplete();

      setIsRetrying(false);
      isRetryingRef.current = false;

      if (isCancelledRef.current) {
        setTimeout(() => {
          onReopenModal();
        }, 100);
        return;
      }

      setModalState("error");
      toast({
        title: t("UNMATCHED_BRANCH_MODAL.TOAST_TITLE"),
        description: t("UNMATCHED_BRANCH_MODAL.TOAST_DESCRIPTION"),
        variant: "destructive",
      });
    }
  };

  // Opening shows the right first screen and closing clears the retry flag. Done while
  // rendering; isRetrying is set and cleared together with isRetryingRef, so it is the
  // same guard the effect below uses.
  const [syncedFrom, setSyncedFrom] = useState<{
    isOpen: boolean;
    skipInitialVerification: boolean;
  } | null>(null);
  if (
    syncedFrom?.isOpen !== isOpen ||
    syncedFrom.skipInitialVerification !== skipInitialVerification
  ) {
    setSyncedFrom({ isOpen, skipInitialVerification });
    if (isOpen) {
      if (!isRetrying) {
        setModalState(skipInitialVerification ? "error" : "loading");
      }
    } else {
      setIsRetrying(false);
    }
  }

  useEffect(() => {
    if (isOpen) {
      if (isRetryingRef.current) {
        return;
      }

      isCancelledRef.current = false;

      if (!skipInitialVerification) {
        // eslint-disable-next-line react-hooks/set-state-in-effect -- only sets state after awaiting refetch()
        void handleBranchVerification();
      }
    } else {
      isRetryingRef.current = false;
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isOpen, skipInitialVerification]);

  const handleClose = () => {
    if (modalState === "loading") {
      isCancelledRef.current = true;
    }

    setIsRetrying(false);
    onClose();
  };

  const handleBackdropClick = () => {
    if (modalState !== "loading") {
      handleClose();
    }
  };

  const handleRetry = () => {
    isRetryingRef.current = true;

    setIsRetrying(true);
    isCancelledRef.current = false;

    onRetry();

    setTimeout(() => {
      if (!isCancelledRef.current) {
        setModalState("loading");
        handleBranchVerification();
      }
    }, 200);
  };

  if (!isOpen) return null;

  const getModalContent = () => {
    switch (modalState) {
      case "loading":
        return {
          title: t("UNMATCHED_BRANCH_MODAL.WAIT_TITLE"),
          content: (
            <div className="flex flex-col items-center justify-center space-x-3">
              <div className="mb-2 py-2">
                <Loader className="h-8 w-8 animate-spin" />
              </div>
              <p className="text-sm leading-relaxed text-medium-emphasis">
                {t("UNMATCHED_BRANCH_MODAL.VERIFYING")}
              </p>
            </div>
          ),
          footer: (
            <Button
              onClick={handleClose}
              variant="outline"
              className="px-4 py-2 text-sm">
              {t("common:CANCEL")}
            </Button>
          ),
        };

      case "error":
        return {
          title: t("UNMATCHED_BRANCH_MODAL.BRANCH_UNAVAILABLE_TITLE"),
          content: (
            <p className="text-sm leading-relaxed text-gray-600">
              {t("UNMATCHED_BRANCH_MODAL.BRANCH_UNAVAILABLE_BODY", {
                branch: repo.branch ?? "",
              })}
            </p>
          ),
          footer: (
            <div className="flex space-x-2">
              <Button
                onClick={handleRetry}
                variant="outline"
                className="px-4 py-2 text-sm"
                disabled={isRetrying || isProcessing}>
                {isRetrying ? (
                  <>
                    <div className="mr-2 h-3 w-3 animate-spin rounded-full border-b-2 border-current"></div>
                    {t("UNMATCHED_BRANCH_MODAL.RETRYING")}
                  </>
                ) : (
                  t("common:RETRY")
                )}
              </Button>
              <Button
                onClick={handleClose}
                variant="outline"
                className="px-4 py-2 text-sm"
                disabled={isRetrying || isProcessing}>
                {t("common:CLOSE")}
              </Button>
            </div>
          ),
        };

      default:
        return null;
    }
  };

  const modalContent = getModalContent();
  if (!modalContent) return null;

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center">
      <button
        type="button"
        aria-label={t("UNMATCHED_BRANCH_MODAL.CLOSE_DIALOG")}
        className="fixed inset-0 cursor-default bg-black/50"
        onClick={handleBackdropClick}
        onKeyDown={(event) => {
          if (event.key !== "Enter" && event.key !== " ") return;
          // Handled here, so the browser does not also click (or scroll on Space).
          event.preventDefault();
          handleBackdropClick();
        }}
      />

      <div className="relative mx-4 w-full max-w-md rounded-lg bg-background shadow-xl dark:border dark:border-border">
        <div className="flex items-center justify-between px-6 py-4">
          <h2 className="text-lg font-semibold">{modalContent.title}</h2>
          <button
            onClick={handleClose}
            className={`p-1 text-gray-400 hover:text-gray-600 ${
              isProcessing ? "hover:text-red-600" : ""
            }`}
            title={
              isProcessing
                ? t("UNMATCHED_BRANCH_MODAL.CANCEL_OPERATION")
                : t("common:CLOSE")
            }>
            <X size={20} />
          </button>
        </div>

        <div className="px-6 pb-4">{modalContent.content}</div>

        <div className="flex justify-end space-x-2 px-6 py-4">
          {modalContent.footer}
        </div>
      </div>
    </div>
  );
}
