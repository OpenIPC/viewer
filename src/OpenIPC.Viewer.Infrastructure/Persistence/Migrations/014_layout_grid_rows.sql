-- Custom rectangular grids (e.g. 4x3): GridSize holds columns, GridRows holds
-- rows. NULL means square (GridSize x GridSize) for backwards compatibility.
ALTER TABLE Layouts ADD COLUMN GridRows INTEGER NULL;
