// Skeleton matching the checkout layout (form column + order summary) so there is no layout shift (components.md §5).
export default function Loading() {
  return (
    <div className="grid animate-pulse gap-8 md:grid-cols-[2fr_1fr]" aria-busy="true" data-testid="loading-checkout">
      <div className="space-y-4">
        <div className="h-7 w-48 rounded bg-neutral-200" />
        <div className="h-10 rounded bg-neutral-100" />
        <div className="h-10 rounded bg-neutral-100" />
        <div className="h-10 rounded bg-neutral-100" />
        <div className="h-12 w-48 rounded bg-neutral-200" />
      </div>
      <div className="h-56 rounded bg-neutral-100" />
    </div>
  );
}
