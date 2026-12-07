UPDATE public.work
SET visibleon = @VisibleOn,
    status = @Faulted
WHERE id = @Id
