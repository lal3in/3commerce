import { AllMessagesProvider } from "@/components/i18n/AllMessagesProvider";

export default function SegmentLayout({ children }: { children: React.ReactNode }) {
  return <AllMessagesProvider>{children}</AllMessagesProvider>;
}
