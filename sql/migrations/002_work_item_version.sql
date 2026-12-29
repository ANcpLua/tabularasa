-- Counts the changes of a work item, so that nobody writes over a change they have not seen.
ALTER TABLE work_items ADD version INT NOT NULL DEFAULT 1;
