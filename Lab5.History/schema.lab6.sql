CREATE TABLE IF NOT EXISTS history_days (
    semester_id UUID NOT NULL CHECK (semester_id <> '00000000-0000-0000-0000-000000000000'),
    day INTEGER NOT NULL CHECK (day BETWEEN 0 AND 99),
    completed BOOLEAN NOT NULL DEFAULT FALSE,
    expelled BOOLEAN NOT NULL DEFAULT FALSE,
    PRIMARY KEY (semester_id, day),
    CHECK (completed OR NOT expelled)
);

CREATE TABLE IF NOT EXISTS lesson_results (
    semester_id UUID NOT NULL,
    day INTEGER NOT NULL,
    subject INTEGER NOT NULL CHECK (subject BETWEEN 0 AND 5),
    attended BOOLEAN NOT NULL,
    asked BOOLEAN NOT NULL,
    PRIMARY KEY (semester_id, day, subject),
    FOREIGN KEY (semester_id, day) REFERENCES history_days (semester_id, day)
);
