-- Completing a claim also ends its hold: visibleon (the receive time plus the claim lease) comes back to the next run at the
-- latest, so a next run due before the lease ends is received on time. Until then enqueueon keeps an overlapping poll from
-- taking the schedule early. LEAST ignores a null, so a completion without a next run leaves the lease as it was.
UPDATE public.schedule
SET enqueuedon = @EnqueuedOn, 
    enqueueon = @EnqueueOn, 
    visibleon = LEAST(visibleon, @EnqueueOn) 
WHERE id = @Id
