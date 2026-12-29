CREATE TABLE "work_items" (
    id          VARCHAR(36)  NOT NULL PRIMARY KEY,
    code        VARCHAR(32)  NOT NULL UNIQUE,
    title       VARCHAR(200) NOT NULL,
    status      VARCHAR(32)  NOT NULL,
    created_utc VARCHAR(40)  NOT NULL,
    version INT NOT NULL DEFAULT 1
);

CREATE INDEX idx_work_items_status ON "work_items" (status);
