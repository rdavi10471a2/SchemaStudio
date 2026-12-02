// OneLakeTableMetadataClient was removed. The OneLake additional-table-metadata API (preview) does not serve Fabric
// Warehouse tables -- a POST returns 404 PathNotFound for a warehouse table that exists -- and Fabric Warehouse has no
// other table-level mechanism for descriptions (sp_addextendedproperty is unsupported there). Warehouse column/table
// descriptions must instead be applied to the semantic model. This file is intentionally empty and can be deleted.
