-- Updated SQL script for Subscription Coupon Rules Engine & Platform Mapping
-- Includes Include/Exclude logic for Plans, Standards, and Institutes

-- 1. Coupon Core Table
CREATE TABLE IF NOT EXISTS `tbl_coupon` (
    `id` INT AUTO_INCREMENT PRIMARY KEY,
    `code` VARCHAR(50) NOT NULL UNIQUE,
    `description` VARCHAR(255),
    `discount_type` INT NOT NULL DEFAULT 1, -- 1: Fixed, 2: Percentage
    `discount_value` DECIMAL(18, 2) NOT NULL,
    `max_discount_amount` DECIMAL(18, 2) NULL,
    `valid_from` DATETIME NOT NULL,
    `valid_to` DATETIME NOT NULL,
    `max_usage_count` INT NOT NULL DEFAULT 0, -- 0 for unlimited
    `per_user_limit` INT NOT NULL DEFAULT 1,
    `used_count` INT NOT NULL DEFAULT 0,
    `is_first_time_user_only` TINYINT(1) NOT NULL DEFAULT 0,
    `is_active` TINYINT(1) NOT NULL DEFAULT 1,
    `created_on` DATETIME NOT NULL,
    `created_by` INT NOT NULL,
    `modified_on` DATETIME NULL,
    `modified_by` INT NULL
);

-- 2. Coupon Standard (Class) Mapping
CREATE TABLE IF NOT EXISTS `tbl_coupon_standard_mapping` (
    `id` INT AUTO_INCREMENT PRIMARY KEY,
    `coupon_id` INT NOT NULL,
    `standard_id` INT NOT NULL,
    `is_excluded` TINYINT(1) NOT NULL DEFAULT 0, -- 0: Included, 1: Excluded
    FOREIGN KEY (`coupon_id`) REFERENCES `tbl_coupon`(`id`)
);

-- 3. Coupon Plan Mapping
CREATE TABLE IF NOT EXISTS `tbl_coupon_plan_mapping` (
    `id` INT AUTO_INCREMENT PRIMARY KEY,
    `coupon_id` INT NOT NULL,
    `plan_id` INT NOT NULL,
    `is_excluded` TINYINT(1) NOT NULL DEFAULT 0, -- 0: Included, 1: Excluded
    FOREIGN KEY (`coupon_id`) REFERENCES `tbl_coupon`(`id`)
);

-- 4. Coupon Institute Mapping
CREATE TABLE IF NOT EXISTS `tbl_coupon_institute_mapping` (
    `id` INT AUTO_INCREMENT PRIMARY KEY,
    `coupon_id` INT NOT NULL,
    `institute_id` INT NOT NULL,
    `is_excluded` TINYINT(1) NOT NULL DEFAULT 0, -- 0: Included, 1: Excluded
    FOREIGN KEY (`coupon_id`) REFERENCES `tbl_coupon`(`id`)
);

-- 5. Coupon Usage Tracking
CREATE TABLE IF NOT EXISTS `tbl_coupon_usage` (
    `id` INT AUTO_INCREMENT PRIMARY KEY,
    `coupon_id` INT NOT NULL,
    `user_id` INT NOT NULL,
    `used_on` DATETIME NOT NULL,
    FOREIGN KEY (`coupon_id`) REFERENCES `tbl_coupon`(`id`)
);

-- 6. Subscription Product Platform Mapping
CREATE TABLE IF NOT EXISTS `tbl_subscription_product_platform_map` (
    `id` INT AUTO_INCREMENT PRIMARY KEY,
    `subscription_product_price_id` INT NOT NULL,
    `platform_id` INT NOT NULL, -- 1: Web, 2: Android, 3: iOS
    `external_product_id` VARCHAR(255) NOT NULL, -- Google/Apple product ID
    `status` TINYINT NOT NULL DEFAULT 1 -- 1: Active, 0: Inactive
);
